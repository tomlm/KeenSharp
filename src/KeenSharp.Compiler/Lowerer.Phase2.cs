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
///   <item>Rule 6: a <c>T[]</c> declared in <c>.keen</c> code is an owned array, <c>global::KeenSharp.OwnedArray&lt;T&gt;</c>,
///   or <c>OwnerArray&lt;T&gt;</c> when <c>T</c> is owned.</item>
///   <item>Rule 7: allocator declarations (<c>using new Pool&lt;T&gt;(...)</c>, <c>using Pool&lt;T&gt; name = ...</c>) become
///   owned fields or locals, dropped after everything else in their scope.</item>
///   <item>Rule 8: <c>new T[n]</c> where an owned array is expected lowers to <c>new OwnedArray&lt;T&gt;(alloc.New(n))</c>
///   for the nearest allocator serving <c>T[]</c> (<c>new(x) T[n]</c> names it), or to <c>OwnedArray&lt;T&gt;.Rent(n)</c>
///   (<c>ArrayPool&lt;T&gt;.Shared</c>) when none does.</item>
///   <item>Rule 10: a consuming method (<c>move this</c>) drops its receiver when it returns, unless it returns <c>this</c>.</item>
/// </list>
/// </summary>
internal sealed partial class Lowerer
{
    /// <summary>The name of the drop flag of a consuming method that may return <c>this</c>.</summary>
    private const string KeepFlag = "__keenKeep";

    /// <summary>The consuming method being lowered, if any.</summary>
    private ConsumingContext? _consuming;

    /// <param name="Keeps">The method returns <c>this</c> somewhere, so it needs a drop flag.</param>
    private sealed record ConsumingContext(bool Keeps);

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

    public override SyntaxNode? VisitParameterList(ParameterListSyntax node)
    {
        var visited = (ParameterListSyntax)base.VisitParameterList(node)!;
        var index = -1;
        for (var i = 0; i < node.Parameters.Count; i++)
        {
            if (node.Parameters[i].Identifier.ValueText == Desugarer.ConsumingParameterName
                && _model.GetDeclaredSymbol(node.Parameters[i]) is { } parameter && OwnershipFacts.IsConsumingMarker(parameter))
            {
                index = i;
            }
        }

        if (index < 0)
        {
            return visited;
        }

        // The marker parameter 'move this' became: the lowered method has no such parameter.
        var parameters = visited.Parameters.Where((_, i) => i != index).ToList();
        var separators = visited.Parameters.GetSeparators().Take(System.Math.Max(0, parameters.Count - 1));
        return visited.WithParameters(SeparatedList(parameters, separators));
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
    /// method's <c>T[]</c> parameter, say) it stays a GC array, which the verifier then checks.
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

        var allocator = ((ExpressionSyntax)Visit(allocatorOriginal)!).WithoutTrivia();
        return LowerArrayCreation(creation, allocator, allocatorOriginal, node);
    }

    /// <summary>
    /// <c>new T[n]</c> as an owned array: <c>new OwnedArray&lt;T&gt;(alloc.New(n))</c> with an allocator (explicit, or the
    /// nearest one serving <c>T[]</c>), <c>OwnedArray&lt;T&gt;.Rent(n)</c> without one. <paramref name="mapNode"/> is the
    /// node the result replaces (the creation, or the <c>new(x)</c> marker call).
    /// </summary>
    private ExpressionSyntax LowerArrayCreation(
        ArrayCreationExpressionSyntax node, ExpressionSyntax? explicitAllocator, ExpressionSyntax? explicitOriginal, ExpressionSyntax? mapNode = null)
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
        else if (explicitAllocator is null && element is not null)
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
            if (_facts.IsNoGC && element is not null)
            {
                Report(KeenDiagnostics.KEEN003_NoAllocator, mapNode,
                    $"No allocator in scope serves '{element.ToDisplayString()}[]', and this assembly is [assembly: NoGC], so the managed default (ArrayPool<{element.ToDisplayString()}>.Shared) is not allowed. Declare one ('using new Pool<{element.ToDisplayString()}>(...)' with a native backing) or write 'new(allocator) {element.ToDisplayString()}[n]'.");
            }

            var template = ParseExpression("__A.Rent(__N)");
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
    private bool IsAllocatorDeclaration(LocalDeclarationStatementSyntax declaration)
        => !declaration.UsingKeyword.IsKind(SyntaxKind.None)
            && declaration.AwaitKeyword.IsKind(SyntaxKind.None)
            && (declaration.Declaration.Variables.All(v => v.Identifier.ValueText.StartsWith(Desugarer.UnnamedAllocatorPrefix, System.StringComparison.Ordinal))
                || OwnershipFacts.ServedElementType(_model.GetTypeInfo(declaration.Declaration.Type).Type) is not null);

    private static bool IsUnnamed(string name) => name.StartsWith(Desugarer.UnnamedAllocatorPrefix, System.StringComparison.Ordinal);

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
        foreach (var statement in statements)
        {
            if (statement is not LocalDeclarationStatementSyntax declaration || !IsAllocatorDeclaration(declaration)
                || OwnershipFacts.ServedElementType(_model.GetTypeInfo(declaration.Declaration.Type).Type) is not { } served)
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

    /// <summary>KEEN004: a consuming method's receiver must be <c>move x</c> or a temporary.</summary>
    private void CheckConsumingCall(InvocationExpressionSyntax node)
    {
        if (node.Expression is MemberBindingExpressionSyntax
            || _model.GetSymbolInfo(node).Symbol is not IMethodSymbol method
            || !OwnershipFacts.IsConsuming(method.OriginalDefinition))
        {
            return;
        }

        var receiver = node.Expression is MemberAccessExpressionSyntax access ? access.Expression : null;
        if (receiver is not null && OwnershipFacts.Strip(receiver) is InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax)
        {
            return;
        }

        var text = receiver is null or ThisExpressionSyntax ? "this" : receiver.ToString();
        Report(KeenDiagnostics.KEEN004_ConsumingReceiver, (SyntaxNode?)receiver ?? node, text == "this"
            ? $"'{method.Name}' consumes its receiver ('move this'), and 'this' can't be moved here. Call it on a value you own: '(move x).{method.Name}(...)'."
            : $"'{method.Name}' consumes its receiver ('move this'), but '{text}' would still own it. Write '(move {text}).{method.Name}(...)', or call it on a temporary.");
    }

    /// <summary>Whether a consuming method's body returns <c>this</c> (the receiver moves to the caller instead of dropping).</summary>
    private static bool ReturnsThis(BlockSyntax? body, ArrowExpressionClauseSyntax? arrow)
        => arrow?.Expression is ThisExpressionSyntax
            || (body?.DescendantNodes().OfType<ReturnStatementSyntax>().Any(r => r.Expression is ThisExpressionSyntax) ?? false);

    /// <summary><c>return this;</c> in a consuming method: <c>{ __keenKeep = true; return this; }</c>, so the drop is skipped.</summary>
    private BlockSyntax KeepThis(ReturnStatementSyntax node, ReturnStatementSyntax visited)
    {
        var set = ParseStatement(KeepFlag + " = true;").WithTrailingTrivia(Space);
        var block = Block(
            Token(SyntaxKind.OpenBraceToken).WithTrailingTrivia(Space),
            List<StatementSyntax>([set, visited.WithoutTrivia().WithTrailingTrivia(Space)]),
            Token(SyntaxKind.CloseBraceToken));
        return MapLike(block, node).WithTriviaFrom(visited);
    }

    /// <summary>
    /// Rule 10: the body runs in <c>try { ... } finally { this.Dispose(); }</c>, so the receiver drops when the method
    /// returns; fields the body took are empty by then. With a <c>return this;</c>, a drop flag skips the drop.
    /// </summary>
    private MethodDeclarationSyntax LowerConsumingMethod(MethodDeclarationSyntax node, MethodDeclarationSyntax visited, IMethodSymbol symbol, ConsumingContext context)
    {
        if (node.ExpressionBody?.Expression is ThisExpressionSyntax || !_facts.IsKeenOwnedType(symbol.ContainingType))
        {
            return visited;
        }

        var drop = context.Keeps ? "if (!" + KeepFlag + ") this.Dispose();" : "this.Dispose();";
        IReadOnlyList<StatementSyntax> prefix = context.Keeps ? [ParseStatement("var " + KeepFlag + " = false;")] : [];
        var body = WrapBody(node.Body, node.ExpressionBody, node.SemicolonToken, visited.Body, visited.ExpressionBody, [drop], symbol, prefix);
        return body is null ? visited : visited.WithBody(body).WithExpressionBody(null).WithSemicolonToken(default);
    }
}
