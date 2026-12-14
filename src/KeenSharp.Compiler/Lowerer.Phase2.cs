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
///   <item>Rule 7: allocator declarations (<c>using new Pool&lt;T&gt;(...)</c>, <c>using Pool&lt;T&gt; name = ...</c>) become
///   owned fields or locals, dropped after everything else in their scope.</item>
///   <item>Rule 8: <c>new T[n]</c> where an owned array is expected lowers to <c>new OwnedArray&lt;T&gt;(alloc.New(n))</c>
///   for the nearest allocator serving <c>T[]</c> (<c>new(x) T[n]</c> names it), or to <c>OwnedArray&lt;T&gt;.New(n)</c>
///   (a GC array, as in C#) when none does.</item>
///   <item>Rule 10: a <c>[ConsumesThis]</c> method drops its receiver when it returns, unless the body moved it; a call
///   on an owned local or parameter moves the receiver with <c>Own.Move(ref x)</c>. A method that returns <c>this</c> on
///   every path gets <c>[ReturnsThis]</c>.</item>
/// </list>
/// </summary>
internal sealed partial class Lowerer
{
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
            ? LowerArrayCreation(node, null, null)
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

    /// <summary><c>new(x) T[n]</c>: the array from the allocator <c>x</c>.</summary>
    private SyntaxNode LowerNewIn(InvocationExpressionSyntax node)
    {
        var allocatorOriginal = node.ArgumentList.Arguments[0].Expression;
        if (node.ArgumentList.Arguments[1].Expression is not ArrayCreationExpressionSyntax creation || !IsLowerableCreation(creation))
        {
            Report(KeenDiagnostics.KEEN001_Syntax, node, "'new(allocator)' needs an array with a size: 'new(pool) T[n]'.");
            return base.VisitInvocationExpression(node)!;
        }

        if (Allocators.IsHeap(_model.GetTypeInfo(allocatorOriginal).Type))
        {
            // new(heap) T[n]: a GC array, whatever pool is in scope.
            return LowerArrayCreation(creation, null, null, node, heap: true);
        }

        var allocator = ((ExpressionSyntax)Visit(allocatorOriginal)!).WithoutTrivia();
        return LowerArrayCreation(creation, allocator, allocatorOriginal, node);
    }

    /// <summary>
    /// <c>new T[n]</c> as an owned array: <c>new OwnedArray&lt;T&gt;(alloc.New(n))</c> with an allocator (explicit, or the
    /// nearest one serving <c>T[]</c>), <c>OwnedArray&lt;T&gt;.New(n)</c> (a GC array) without one. <paramref name="mapNode"/> is the
    /// node the result replaces (the creation, or the <c>new(x)</c> marker call).
    /// </summary>
    private ExpressionSyntax LowerArrayCreation(
        ArrayCreationExpressionSyntax node, ExpressionSyntax? explicitAllocator, ExpressionSyntax? explicitOriginal, ExpressionSyntax? mapNode = null, bool heap = false)
    {
        mapNode ??= node;
        var arrayType = (IArrayTypeSymbol?)_model.GetTypeInfo(node).Type;
        var element = arrayType?.ElementType;
        var visitedType = (ArrayTypeSyntax)Visit(node.Type)!;
        var size = visitedType.RankSpecifiers[0].Sizes[0].WithoutTrivia();
        var ranks = visitedType.RankSpecifiers.Count;
        var innermost = arrayType is null ? null : Innermost(arrayType);
        var elementSyntax = innermost is null ? visitedType.ElementType.WithoutTrivia() : WrapArray(visitedType.ElementType.WithoutTrivia(), innermost, ranks, 1);
        var owner = ranks > 1 || _facts.IsOwned(innermost);
        var lowered = ArrayWrapper(owner, elementSyntax);

        var allocator = explicitAllocator;
        if (explicitAllocator is not null && element is not null && explicitOriginal is not null
            && !Serves(_model.GetTypeInfo(explicitOriginal).Type, element))
        {
            Report(KeenDiagnostics.KEEN001_Syntax, mapNode,
                $"'{explicitOriginal}' doesn't serve '{element.ToDisplayString()}[]': a Pool<{element.ToDisplayString()}> does.");
        }
        else if (explicitAllocator is null && element is not null && !heap)
        {
            allocator = ResolveAllocator(node, element);
        }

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
        => OwnershipFacts.ServedElementType(allocator) is { } served && SymbolEqualityComparer.Default.Equals(served, element);

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 7: allocators, and where 'new T[n]' finds one
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A block allocator: a <c>using</c> local that an unnamed <c>using new A(...);</c> desugared to, or a named
    /// <c>using Pool&lt;T&gt; name = ...;</c>. The compiler drops it (rule 3) instead of C#'s <c>using</c>.
    /// </summary>
    private bool IsAllocatorDeclaration(LocalDeclarationStatementSyntax declaration) => Allocators.IsAllocatorDeclaration(declaration, _model);

    private static bool IsUnnamed(string name) => Allocators.IsUnnamed(name);

    /// <summary>
    /// The allocator serving <c>element[]</c> at <paramref name="site"/>: the innermost block allocator declared before it,
    /// then the type's allocators (in an instance member). Null when none does.
    /// </summary>
    private ExpressionSyntax? ResolveAllocator(SyntaxNode site, ITypeSymbol element)
    {
        for (SyntaxNode child = site, parent = site.Parent!; parent is not null; child = parent, parent = parent.Parent!)
        {
            if (parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or BaseTypeDeclarationSyntax or FieldDeclarationSyntax or PropertyDeclarationSyntax)
            {
                break;
            }

            IReadOnlyList<StatementSyntax>? statements = parent switch
            {
                BlockSyntax block => block.Statements,
                SwitchSectionSyntax section => section.Statements,
                CompilationUnitSyntax unit => [.. unit.Members.OfType<GlobalStatementSyntax>().Select(g => g.Statement)],
                _ => null,
            };
            var statement = child is GlobalStatementSyntax global ? global.Statement : child as StatementSyntax;
            if (statements is null || statement is null)
            {
                continue;
            }

            for (var j = IndexOf(statements, statement) - 1; j >= 0; j--)
            {
                if (statements[j] is LocalDeclarationStatementSyntax declaration
                    && IsAllocatorDeclaration(declaration)
                    && Serves(_model.GetTypeInfo(declaration.Declaration.Type).Type, element))
                {
                    return IdentifierName(Escape(declaration.Declaration.Variables[0].Identifier.ValueText));
                }
            }
        }

        // Class allocators: only from an instance member's body. A field or property initializer can't use 'this', so
        // an array created there comes from the default.
        var member = _model.GetEnclosingSymbol(site.SpanStart);
        while (member is IMethodSymbol { MethodKind: MethodKind.LambdaMethod or MethodKind.AnonymousFunction or MethodKind.LocalFunction })
        {
            member = member.ContainingSymbol;
        }

        if (member is null or IFieldSymbol or IPropertySymbol || member.IsStatic || member.ContainingType is not { } type)
        {
            return null;
        }

        var allocators = type.GetMembers().OfType<IFieldSymbol>()
            .Where(f => OwnershipFacts.IsAllocatorField(f) && Serves(f.Type, element))
            .ToList();
        if (allocators.Count == 0)
        {
            return null;
        }

        if (allocators.Count > 1 && allocators.All(a => !IsUnnamed(a.Name)))
        {
            var e = element.ToDisplayString();
            Report(KeenDiagnostics.KEEN005_AmbiguousAllocator, site,
                $"'{allocators[0].Name}' and '{allocators[1].Name}' both serve '{e}[]' here. Write 'new({allocators[0].Name}) {e}[n]' to pick one.");
        }

        return ParseExpression("this." + Escape(allocators[0].Name));
    }

    private static int IndexOf(IReadOnlyList<StatementSyntax> statements, StatementSyntax statement)
    {
        for (var i = 0; i < statements.Count; i++)
        {
            if (statements[i] == statement)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>KEEN005: two allocators declared in one block serve the same type, and one of them is unnamed.</summary>
    private void CheckBlockAllocators(IReadOnlyList<StatementSyntax> statements)
    {
        var seen = new List<(VariableDeclaratorSyntax Declarator, ITypeSymbol Served)>();
        VariableDeclaratorSyntax? objects = null;
        foreach (var statement in statements)
        {
            if (statement is not LocalDeclarationStatementSyntax declaration || !IsAllocatorDeclaration(declaration))
            {
                continue;
            }

            var allocatorType = _model.GetTypeInfo(declaration.Declaration.Type).Type;
            if (Allocators.ServesObjects(allocatorType))
            {
                var current = declaration.Declaration.Variables[0];
                if (objects is not null && (IsUnnamed(current.Identifier.ValueText) || IsUnnamed(objects.Identifier.ValueText)))
                {
                    Report(KeenDiagnostics.KEEN005_AmbiguousAllocator, current,
                        "Another allocator in this block already serves objects ('new C(...)'), and an unnamed one could never be picked over it. Name both and write 'new(name) C(...)'.");
                }

                objects = current;
            }

            if (OwnershipFacts.ServedElementType(allocatorType) is not { } served)
            {
                continue;
            }

            var declarator = declaration.Declaration.Variables[0];
            foreach (var (earlier, earlierServed) in seen)
            {
                if (SymbolEqualityComparer.Default.Equals(served, earlierServed)
                    && (IsUnnamed(declarator.Identifier.ValueText) || IsUnnamed(earlier.Identifier.ValueText)))
                {
                    ReportDuplicateAllocator(declarator, served);
                    break;
                }
            }

            seen.Add((declarator, served));
        }
    }

    /// <summary>KEEN005: two allocator fields of one type serve the same type, and one of them is unnamed.</summary>
    private void CheckTypeAllocators(INamedTypeSymbol type)
    {
        var seen = new List<IFieldSymbol>();
        foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(OwnershipFacts.IsAllocatorField))
        {
            if (OwnershipFacts.ServedElementType(field.Type) is not { } served)
            {
                continue;
            }

            if (seen.Any(earlier => Serves(earlier.Type, served) && (IsUnnamed(field.Name) || IsUnnamed(earlier.Name)))
                && field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax declarator
                && declarator.SyntaxTree == _tree)
            {
                ReportDuplicateAllocator(declarator, served);
            }

            seen.Add(field);
        }
    }

    private void ReportDuplicateAllocator(VariableDeclaratorSyntax declarator, ITypeSymbol served)
    {
        var e = served.ToDisplayString();
        Report(KeenDiagnostics.KEEN005_AmbiguousAllocator, declarator,
            $"Another allocator in this scope already serves '{e}[]', and an unnamed one could never be picked over it. Name both ('using Pool<{e}> name = ...') and write 'new(name) {e}[n]'.");
    }

    /// <summary>Removes the <c>[global::__KeenAllocator]</c> marker from an allocator field, keeping its leading trivia.</summary>
    private static FieldDeclarationSyntax RemoveAllocatorAttribute(FieldDeclarationSyntax visited)
    {
        var list = visited.AttributeLists.FirstOrDefault(l => l.Attributes.Any(a => a.Name.ToString().EndsWith(Desugarer.AllocatorAttributeName, System.StringComparison.Ordinal)));
        if (list is null)
        {
            return visited;
        }

        var leading = list.GetLeadingTrivia();
        var without = visited.WithAttributeLists(visited.AttributeLists.Remove(list));
        var first = without.GetFirstToken();
        return without.ReplaceToken(first, first.WithLeadingTrivia(leading));
    }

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
