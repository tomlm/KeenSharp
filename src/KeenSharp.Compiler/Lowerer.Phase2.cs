using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace KeenSharp.Compiler;

/// <summary>
/// Milestone 2, phase 2 lowering rules (docs/milestone2.md):
/// <list type="bullet">
///   <item>Rule 6: a <c>T[]</c> declared in <c>.ks</c> code is an owned array, <c>global::KeenSharp.OwnedArray&lt;T&gt;</c>,
///   or <c>OwnerArray&lt;T&gt;</c> when <c>T</c> is owned.</item>
///   <item>Rule 7: allocators are ordinary owned locals and fields (an allocator field drops after the other owned
///   fields, which may have come from it).</item>
///   <item>Rule 8: <c>new T[n]</c> where an owned array is expected lowers to <c>OwnedArray&lt;T&gt;.New(n)</c> (a GC
///   array, as in C#), and <c>new(pool) T[n]</c> to <c>new OwnedArray&lt;T&gt;(pool.New(n))</c>. <c>Span&lt;T&gt; s =
///   new(x) T[n];</c> takes a span from a pool (<c>x.Rent</c>, returned at the end of the block) or an arena
///   (<c>x.NewArray&lt;T&gt;</c>, freed with it).</item>
///   <item>Rule 10: a <c>[ConsumesThis]</c> method drops its receiver when it returns, unless the body moved it; a call
///   on an owned local or parameter moves the receiver with <c>Own.Move(ref x)</c>. A method that returns <c>this</c> on
///   every path gets <c>[ReturnsThis]</c>.</item>
/// </list>
/// </summary>
internal sealed partial class Lowerer
{
    /// <summary>The spans from pools declared so far in this file: each gets its own token, <c>__keenBuf0</c>, ...</summary>
    private int _poolSpans;

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 6: owned array types
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The lowered form of a declared <c>T[]</c> (<paramref name="visited"/>, of type <paramref name="type"/>):
    /// <c>global::KeenSharp.OwnedArray&lt;T&gt;</c>, or <c>OwnerArray&lt;T&gt;</c> for owned elements; <c>T[][]</c> becomes
    /// <c>OwnerArray&lt;OwnedArray&lt;T&gt;&gt;</c>. A trailing <c>?</c> goes: the lowered type is a struct, empty by default.
    /// </summary>
    private TypeSyntax LowerDeclaredType(ITypeSymbol type, TypeSyntax visited)
    {
        switch (visited)
        {
            case RefTypeSyntax refType:
                return refType.WithType(LowerDeclaredType(type, refType.Type));
            case NullableTypeSyntax { ElementType: ArrayTypeSyntax } nullable:
                return LowerDeclaredType(type, nullable.ElementType).WithTriviaFrom(nullable);
            case ArrayTypeSyntax array when array.RankSpecifiers.All(r => r.Rank == 1):
                var lowered = WrapArray(array.ElementType.WithoutTrivia(), Innermost(type), array.RankSpecifiers.Count, 0);
                return MapToFirst(lowered, visited).WithTriviaFrom(visited);
            default:
                return visited;
        }
    }

    /// <summary>The element type at the bottom of nested arrays.</summary>
    private static ITypeSymbol Innermost(ITypeSymbol type)
    {
        while (type is IArrayTypeSymbol array)
        {
            type = array.ElementType;
        }

        return type;
    }

    /// <summary>
    /// <paramref name="element"/> wrapped in owned arrays for rank specifiers <paramref name="from"/> up to
    /// <paramref name="ranks"/>: the innermost is an <c>OwnerArray</c> when <paramref name="innermost"/> is owned, the
    /// others always are (their elements are owned arrays).
    /// </summary>
    private TypeSyntax WrapArray(TypeSyntax element, ITypeSymbol innermost, int ranks, int from)
    {
        var type = element;
        for (var k = ranks - 1; k >= from; k--)
        {
            type = ArrayWrapper(k == ranks - 1 ? _facts.IsOwned(innermost) : true, type);
        }

        return type;
    }

    private static TypeSyntax ArrayWrapper(bool owner, TypeSyntax element)
    {
        var template = ParseTypeName("global::KeenSharp." + (owner ? "OwnerArray" : "OwnedArray") + "<__T>");
        return template.ReplaceNode(Placeholder(template, "__T"), element);
    }

    private static IdentifierNameSyntax Placeholder(SyntaxNode template, string name)
        => template.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().First(i => i.Identifier.ValueText == name);

    /// <summary>Gives the tokens of <paramref name="node"/> with no position the position of the first token of <paramref name="like"/>.</summary>
    private static T MapToFirst<T>(T node, SyntaxNode like)
        where T : SyntaxNode
        => AnnotatedPosition(like.GetFirstToken()) is var (line, column) ? MapTo(node, line, column) : node;

    public override SyntaxNode? VisitParameter(ParameterSyntax node)
    {
        var visited = (ParameterSyntax)base.VisitParameter(node)!;
        if (visited.Type is not null && _model.GetDeclaredSymbol(node) is { } parameter && _facts.IsOwnedArray(parameter))
        {
            visited = visited.WithType(LowerDeclaredType(parameter.Type, visited.Type));
        }

        return visited;
    }

    public override SyntaxNode? VisitPropertyDeclaration(PropertyDeclarationSyntax node)
    {
        var visited = (PropertyDeclarationSyntax)base.VisitPropertyDeclaration(node)!;
        return _model.GetDeclaredSymbol(node) is { } property && _facts.IsOwnedArray(property)
            ? visited.WithType(LowerDeclaredType(property.Type, visited.Type))
            : visited;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 8: new T[n]
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitArrayCreationExpression(ArrayCreationExpressionSyntax node)
        => IsLowerableCreation(node) && IsOwnedArrayContext(node)
            ? LowerArrayCreation(node, null)
            : base.VisitArrayCreationExpression(node);

    /// <summary><c>new T[n]</c> (or <c>new T[n][]</c>): one size, rank 1, no initializer.</summary>
    private static bool IsLowerableCreation(ArrayCreationExpressionSyntax node)
        => node.Initializer is null
            && node.Type.RankSpecifiers.All(r => r.Rank == 1)
            && node.Type.RankSpecifiers[0].Sizes[0] is not OmittedArraySizeExpressionSyntax;

    /// <summary>
    /// Whether the array <paramref name="node"/> creates goes where an owned array is expected: an owned-array local,
    /// field or property, an owned-array parameter, or the return value of a method returning one. Elsewhere (a C#
    /// method's <c>T[]</c> parameter, say) it stays a GC array.
    /// </summary>
    private bool IsOwnedArrayContext(ExpressionSyntax node)
    {
        var current = (SyntaxNode)node;
        var parent = node.Parent;
        while (parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
        {
            current = parent;
            parent = parent.Parent;
        }

        switch (parent)
        {
            case EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator }:
                return declarator.Parent?.Parent is LocalDeclarationStatementSyntax
                    ? _facts.IsOwnedArrayLocal(declarator, _model)
                    : _model.GetDeclaredSymbol(declarator) is IFieldSymbol field && _facts.IsOwnedArray(field);
            case EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax property }:
                return _model.GetDeclaredSymbol(property) is { } propertySymbol && _facts.IsOwnedArray(propertySymbol);
            case AssignmentExpressionSyntax assignment when assignment.Right == current:
                return _facts.IsOwnedArrayLocation(assignment.Left, _model);
            case ArgumentSyntax argument:
                return _model.GetOperation(argument) is IArgumentOperation { Parameter: { } parameter } && _facts.IsOwnedArray(parameter.OriginalDefinition);
            case ReturnStatementSyntax or ArrowExpressionClauseSyntax:
                return _model.GetEnclosingSymbol(parent.SpanStart) is IMethodSymbol method
                    && (_facts.IsOwnedArray(method) || (method.AssociatedSymbol is IPropertySymbol accessed && _facts.IsOwnedArray(accessed)));
            case ConditionalExpressionSyntax conditional when conditional.WhenTrue == current || conditional.WhenFalse == current:
                return IsOwnedArrayContext(conditional);
            default:
                return false;
        }
    }

    /// <summary>
    /// <c>new(x) T[n]</c> as an expression: an owned array from the pool <c>x</c> where an owned array is expected, or a
    /// span from the arena <c>x</c>. A span from a pool needs an owner, so it is only a declaration's initializer
    /// (<see cref="LowerPoolSpanDeclaration"/>).
    /// </summary>
    private SyntaxNode LowerNewIn(InvocationExpressionSyntax node)
    {
        var allocatorOriginal = Allocators.AllocatorOf(node);
        if (node.ArgumentList.Arguments[1].Expression is not ArrayCreationExpressionSyntax creation || !IsLowerableCreation(creation))
        {
            Report(KeenDiagnostics.KEEN001_Syntax, node, "'new(allocator)' needs an array with a size: 'new(pool) T[n]'.");
            return base.VisitInvocationExpression(node)!;
        }

        var allocatorType = _model.GetTypeInfo(allocatorOriginal).Type;
        var element = (_model.GetTypeInfo(creation).Type as IArrayTypeSymbol)?.ElementType;
        var allocator = ((ExpressionSyntax)Visit(allocatorOriginal)!).WithoutTrivia();
        switch (Allocators.KindOf(allocatorType))
        {
            case AllocatorKind.Arena when creation.Type.RankSpecifiers.Count == 1 && element is { IsUnmanagedType: true } && !IsOwnedArrayContext(node):
                // A span from the arena, freed with it: x.NewArray<T>(n).
                var size = ((ExpressionSyntax)Visit(creation.Type.RankSpecifiers[0].Sizes[0])!).WithoutTrivia();
                var template = ParseExpression("__P.NewArray<__T>(__N)");
                var call = template.ReplaceNodes(
                    template.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.ValueText is "__P" or "__N"),
                    (original, _) => original.Identifier.ValueText == "__P" ? allocator : size);
                call = call.ReplaceNode(call.DescendantNodes().OfType<IdentifierNameSyntax>().First(i => i.Identifier.ValueText == "__T"), Visit(creation.Type.ElementType)!.WithoutTrivia());
                return MapLike(call, node).WithTriviaFrom(node);

            case AllocatorKind.Arena:
                Report(KeenDiagnostics.KEEN001_Syntax, node,
                    $"An arena hands out spans of unmanaged values, freed with it: write 'Span<{element?.ToDisplayString() ?? "T"}> s = new({allocatorOriginal}) {element?.ToDisplayString() ?? "T"}[n];'.");
                break;

            case AllocatorKind.BufferPool when allocatorType is INamedTypeSymbol { Name: "Pool", Arity: 1 } && IsOwnedArrayContext(node):
                if (element is not null && !Serves(allocatorType, element))
                {
                    Report(KeenDiagnostics.KEEN001_Syntax, node,
                        $"'{allocatorOriginal}' doesn't serve '{element.ToDisplayString()}[]': a Pool<{element.ToDisplayString()}> does.");
                    break;
                }

                return LowerArrayCreation(creation, allocator, node);

            case AllocatorKind.BufferPool:
                Report(KeenDiagnostics.KEEN001_Syntax, node,
                    $"A buffer from a pool needs an owner: declare it, 'Span<{element?.ToDisplayString() ?? "T"}> buf = new({allocatorOriginal}) {element?.ToDisplayString() ?? "T"}[n];' (returned to the pool at the end of the block){(allocatorType is INamedTypeSymbol { Name: "Pool", Arity: 1 } ? $" or '{element?.ToDisplayString() ?? "T"}[] buf = ...' (an owned array)" : string.Empty)}.");
                break;

            default:
                Report(KeenDiagnostics.KEEN001_Syntax, node,
                    $"'{allocatorOriginal}' isn't an allocator: 'new(x) T[n]' takes a pool (Pool<T>, NativePool<T>) or an arena (Arena, NativeArena).");
                break;
        }

        return LowerArrayCreation(creation, null, node);
    }

    /// <summary>
    /// <c>Span&lt;T&gt; buf = new(pool) T[n];</c> with the rest of the block: <c>scoped Span&lt;T&gt; buf = pool.Rent(n, out
    /// var __keenBuf0); try { rest } finally { pool.Return(__keenBuf0); }</c>. The token is the hidden owner, and the
    /// compiler returns the buffer at the end of the block, on every path out of it. <c>scoped</c> keeps the span from
    /// being returned. Null when the declaration isn't one.
    /// </summary>
    private List<StatementSyntax>? LowerPoolSpanDeclaration(LocalDeclarationStatementSyntax declaration, System.Func<List<StatementSyntax>> rest, DropSite site)
    {
        if (declaration.Declaration.Variables is not [{ Initializer.Value: InvocationExpressionSyntax marker } variable]
            || OwnershipFacts.MarkerName(marker) != "NewIn"
            || _model.GetDeclaredSymbol(variable) is not ILocalSymbol local
            || local.Type is not INamedTypeSymbol { Name: "Span" or "ReadOnlySpan", Arity: 1, ContainingNamespace.Name: "System" }
            || Allocators.KindOf(_model.GetTypeInfo(Allocators.AllocatorOf(marker)).Type) != AllocatorKind.BufferPool
            || marker.ArgumentList.Arguments[1].Expression is not ArrayCreationExpressionSyntax { Type.RankSpecifiers.Count: 1 } creation
            || !IsLowerableCreation(creation))
        {
            return null;
        }

        var allocatorOriginal = Allocators.AllocatorOf(marker);
        var allocatorType = _model.GetTypeInfo(allocatorOriginal).Type;
        var element = (_model.GetTypeInfo(creation).Type as IArrayTypeSymbol)?.ElementType;
        if (element is not null && !Serves(allocatorType, element))
        {
            Report(KeenDiagnostics.KEEN001_Syntax, marker,
                $"'{allocatorOriginal}' doesn't serve '{element.ToDisplayString()}[]': its buffers hold '{Allocators.ServedElementType(allocatorType)?.ToDisplayString()}'.");
            return null;
        }

        if (OwnershipFacts.Strip(allocatorOriginal) is not (IdentifierNameSyntax or MemberAccessExpressionSyntax or ThisExpressionSyntax))
        {
            Report(KeenDiagnostics.KEEN001_Syntax, marker,
                $"'new(x) T[n]' into a span needs the pool as a variable, a field or a property: the buffer goes back to it at the end of the block. Declare it first: 'var pool = {allocatorOriginal};'.");
            return null;
        }

        var token = "__keenBuf" + _poolSpans++.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var allocator = ((ExpressionSyntax)Visit(allocatorOriginal)!).WithoutTrivia();
        var size = ((ExpressionSyntax)Visit(creation.Type.RankSpecifiers[0].Sizes[0])!).WithoutTrivia();
        var indent = IndentOf(declaration.GetFirstToken());
        var type = ((TypeSyntax)Visit(declaration.Declaration.Type)!).WithoutTrivia();
        var text = indent + "scoped __TYPE " + Escape(variable.Identifier.ValueText) + " = __P.Rent(__N, out var " + token + ");" + _newLine;
        var lowered = (LocalDeclarationStatementSyntax)ParseStatement(text);
        lowered = lowered.ReplaceNodes(
            lowered.DescendantNodes().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.ValueText is "__TYPE" or "__P" or "__N"),
            (original, _) => original.Identifier.ValueText switch
            {
                "__TYPE" => type.WithTrailingTrivia(Space),
                "__P" => allocator,
                _ => size,
            });
        lowered = MapLike(lowered, declaration).WithLeadingTrivia(declaration.GetLeadingTrivia());
        return [lowered, TryFinally(rest(), [allocator + ".Return(" + token + ");"], site)];
    }

    /// <summary>
    /// <c>new T[n]</c> as an owned array: <c>new OwnedArray&lt;T&gt;(pool.New(n))</c> from a pool,
    /// <c>OwnedArray&lt;T&gt;.New(n)</c> (a GC array) without one. <paramref name="mapNode"/> is the node the result
    /// replaces (the creation, or the <c>new(x)</c> marker call).
    /// </summary>
    private ExpressionSyntax LowerArrayCreation(ArrayCreationExpressionSyntax node, ExpressionSyntax? allocator, ExpressionSyntax? mapNode = null)
    {
        mapNode ??= node;
        var arrayType = (IArrayTypeSymbol?)_model.GetTypeInfo(node).Type;
        var visitedType = (ArrayTypeSyntax)Visit(node.Type)!;
        var size = visitedType.RankSpecifiers[0].Sizes[0].WithoutTrivia();
        var ranks = visitedType.RankSpecifiers.Count;
        var innermost = arrayType is null ? null : Innermost(arrayType);
        var elementSyntax = innermost is null ? visitedType.ElementType.WithoutTrivia() : WrapArray(visitedType.ElementType.WithoutTrivia(), innermost, ranks, 1);
        var owner = ranks > 1 || _facts.IsOwned(innermost);
        var lowered = ArrayWrapper(owner, elementSyntax);

        ExpressionSyntax result;
        if (allocator is not null)
        {
            var template = ParseExpression("new __A(__P.New(__N))");
            result = template.ReplaceNodes(
                [Placeholder(template, "__A"), Placeholder(template, "__P"), Placeholder(template, "__N")],
                (original, _) => original.Identifier.ValueText switch
                {
                    "__A" => lowered,
                    "__P" => allocator,
                    _ => size,
                });
        }
        else
        {
            var template = ParseExpression("__A.New(__N)");
            result = template.ReplaceNodes(
                [Placeholder(template, "__A"), Placeholder(template, "__N")],
                (original, _) => original.Identifier.ValueText == "__A" ? lowered : size);
        }

        return MapLike(result, mapNode).WithTriviaFrom(mapNode);
    }

    private static bool Serves(ITypeSymbol? allocator, ITypeSymbol element)
        => Allocators.ServedElementType(allocator) is { } served && SymbolEqualityComparer.Default.Equals(served, element);

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 10: consuming methods
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A call of a <c>[ConsumesThis]</c> method on an owned local or parameter, <c>b.Build()</c>: the receiver moves with
    /// Patina's clearing move, <c>global::Patina.Own.Move(ref b).Build()</c>. Patina would move <c>b</c> anyway; clearing
    /// it keeps the drop at the end of its scope from disposing the builder a second time. Null for any other call.
    /// </summary>
    private ExpressionSyntax? LowerConsumingCall(InvocationExpressionSyntax node)
    {
        if (node.Expression is not MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } access
            || ManagedVariable(access.Expression) is null
            || _model.GetSymbolInfo(node).Symbol is not IMethodSymbol method
            || !OwnershipFacts.IsConsuming(method))
        {
            return null;
        }

        var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;
        var visitedAccess = (MemberAccessExpressionSyntax)visited.Expression;
        var receiver = MapLike(OwnCall("Move", visitedAccess.Expression.WithoutTrivia()), access.Expression)
            .WithTriviaFrom(visitedAccess.Expression);
        return visited.WithExpression(visitedAccess.WithExpression(receiver));
    }

    /// <summary>
    /// Whether the body of a <c>[ConsumesThis]</c> method moves <c>this</c> itself: it returns <c>this</c>, passes it to
    /// an owning parameter, or calls another <c>[ConsumesThis]</c> method on it. Then the compiler writes no drop, and
    /// Patina checks that every path releases or moves the receiver (PAT001).
    /// </summary>
    private bool MovesThis(MethodDeclarationSyntax node)
    {
        if (node.ExpressionBody is { } arrow && OwnershipFacts.Strip(arrow.Expression) is ThisExpressionSyntax)
        {
            return true;
        }

        foreach (var child in BodyNodes(node))
        {
            switch (child)
            {
                case ReturnStatementSyntax { Expression: { } value } when OwnershipFacts.Strip(value) is ThisExpressionSyntax:
                    return true;
                case ArgumentSyntax argument when OwnershipFacts.Strip(argument.Expression) is ThisExpressionSyntax
                    && _model.GetOperation(argument) is IArgumentOperation { Parameter: { } parameter }
                    && _facts.TakesOwnership(parameter):
                    return true;
                case InvocationExpressionSyntax call when _model.GetOperation(call) is IInvocationOperation
                    {
                        Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance },
                    } invocation
                    && OwnershipFacts.IsConsuming(invocation.TargetMethod):
                    return true;
            }
        }

        return false;
    }

    /// <summary>The nodes of a method's body, without the bodies of its lambdas and local functions.</summary>
    private static IEnumerable<SyntaxNode> BodyNodes(MethodDeclarationSyntax node)
        => ((SyntaxNode?)node.Body ?? node.ExpressionBody)?.DescendantNodes(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)) ?? [];

    /// <summary>
    /// Rule 10: a <c>[ConsumesThis]</c> method's body runs in <c>try { ... } finally { this.Dispose(); }</c>, so the
    /// receiver drops when the method returns, the way Patina wants <c>this</c> discharged (released on every path).
    /// Fields the body took are empty by then.
    /// </summary>
    private MethodDeclarationSyntax LowerConsumingMethod(MethodDeclarationSyntax node, MethodDeclarationSyntax visited, IMethodSymbol symbol)
    {
        var body = WrapBody(node.Body, node.ExpressionBody, node.SemicolonToken, visited.Body, visited.ExpressionBody, ["this.Dispose();"], symbol, []);
        return body is null ? visited : visited.WithBody(body).WithExpressionBody(null).WithSemicolonToken(default);
    }

    /// <summary>
    /// Whether to emit <c>[ReturnsThis]</c> on <paramref name="symbol"/>: a non-abstract instance method of a <c>.ks</c>
    /// class whose every <c>return</c> (or expression body) is <c>this</c>, returning the class, a base class or an
    /// interface of it. Not when the method already says so, or is <c>[ConsumesThis]</c> (PAT031). A struct's
    /// <c>return this</c> is a copy, not the receiver, so structs are left alone.
    /// </summary>
    private bool InfersReturnsThis(MethodDeclarationSyntax node, IMethodSymbol symbol)
    {
        if (symbol.IsStatic || symbol.IsAbstract || symbol.ReturnsVoid || symbol.IsAsync || symbol.ReturnsByRef || symbol.ReturnsByRefReadonly
            || symbol.MethodKind is not (MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation)
            || symbol.ContainingType is not { TypeKind: TypeKind.Class } type
            || !ReturnsReceiverType(type, symbol.ReturnType)
            || OwnershipFacts.DeclaresReturnsThis(symbol)
            || OwnershipFacts.IsConsuming(symbol))
        {
            return false;
        }

        if (node.ExpressionBody is { } arrow)
        {
            return OwnershipFacts.Strip(arrow.Expression) is ThisExpressionSyntax;
        }

        var returns = BodyNodes(node).OfType<ReturnStatementSyntax>().ToList();
        return returns.Count > 0 && returns.All(r => r.Expression is { } value && OwnershipFacts.Strip(value) is ThisExpressionSyntax);
    }

    /// <summary>Whether <paramref name="returned"/> is <paramref name="type"/>, one of its base classes, or one of its interfaces.</summary>
    private static bool ReturnsReceiverType(INamedTypeSymbol type, ITypeSymbol returned)
    {
        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, returned))
            {
                return true;
            }
        }

        return type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, returned));
    }
}
