using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace KeenSharp.Compiler;

/// <summary>
/// Milestone 2, phase 3 (docs/milestone2.md): owned classes allocated from a scope allocator.
/// <list type="bullet">
///   <item><c>new C(args)</c> of an arena class (<see cref="OwnershipFacts.IsArenaClass"/>) with an allocator serving
///   objects in scope lowers to <c>C.__KeenNew(ref alloc, args)</c>: an object from the arena, with the constructor body
///   run on it (<c>__KeenInit</c>). The class gets <c>IArenaObject&lt;C&gt;</c>, a blank constructor for the arena, and
///   an <c>__KeenInit</c>/<c>__KeenNew</c> pair per constructor.</item>
///   <item>A <c>uses allocator</c> method gets a hidden first parameter <c>ref __TKeenAlloc __keenAlloc</c>, generic over
///   the allocator type; each call passes the caller's innermost allocator (KEEN009 when there is none).</item>
///   <item>Hoisting: an unnamed <c>using new Arena();</c> that starts a loop body becomes one arena before the
///   outermost loop it can be hoisted out of, reset at the end of every iteration of its own loop.</item>
/// </list>
/// </summary>
internal sealed partial class Lowerer
{
    private const string InitName = "__KeenInit";
    private const string NewName = "__KeenNew";

    /// <summary>The debug check (<see cref="KeenCompileOptions.ArenaChecks"/>): the field, the setter, and the checking accessor.</summary>
    private const string GenerationField = "__keenGeneration";
    private const string StampName = "__KeenStamp";
    private const string LiveName = "__KeenLive";

    /// <summary>Loop statements, and the block allocators hoisted out of the loops inside them to just before them.</summary>
    private readonly Dictionary<StatementSyntax, List<LocalDeclarationStatementSyntax>> _hoistTargets = new();

    /// <summary>Block allocator declarations hoisted out of their loop: the loop body resets them instead.</summary>
    private readonly HashSet<LocalDeclarationStatementSyntax> _hoisted = new();

    // ---------------------------------------------------------------------------------------------------------------
    // new C(args) from an arena
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        => LowerObjectCreation(node) ?? base.VisitObjectCreationExpression(node);

    public override SyntaxNode? VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node)
        => LowerObjectCreation(node) ?? base.VisitImplicitObjectCreationExpression(node);

    /// <summary>
    /// <c>new C(args)</c> of an arena class with an allocator serving objects in scope (the innermost block allocator,
    /// the caller's allocator, a class allocator): <c>C.__KeenNew(ref alloc, args)</c>. Null otherwise: with nothing
    /// in scope, an object initializer, or a class whose drop does something (an arena never runs drops), the object
    /// comes from the heap, as in C#.
    /// </summary>
    private ExpressionSyntax? LowerObjectCreation(BaseObjectCreationExpressionSyntax node)
    {
        if (Allocators.IsInNewObjectIn(node)
            || _model.GetTypeInfo(node).Type is not INamedTypeSymbol type
            || !_facts.IsArenaClass(type))
        {
            return null;
        }

        var allocator = node.Initializer is null ? Allocators.ResolveObjectAllocator(node, _model) : null;
        if (allocator is null)
        {
            if (_facts.IsNativeClass(type))
            {
                Report(KeenDiagnostics.KEEN010_NotArenaClass, node,
                    $"'{type.Name}' is a struct in native memory (it is allocated from a NativeArena elsewhere), so every 'new {type.Name}(...)' needs a NativeArena in scope{(node.Initializer is null ? string.Empty : " and no object initializer")}.");
            }

            return null;
        }

        return LowerArenaNew(node, type, ParseExpression(allocator.Expression), node, _facts.BackingAt(allocator, node, _model));
    }

    /// <summary><c>new(x) C(args)</c>: the object from the allocator <c>x</c>.</summary>
    private SyntaxNode LowerNewObjectIn(InvocationExpressionSyntax node)
    {
        var allocatorOriginal = node.ArgumentList.Arguments[0].Expression;
        var creation = (BaseObjectCreationExpressionSyntax)node.ArgumentList.Arguments[1].Expression;
        var type = _model.GetTypeInfo(creation).Type as INamedTypeSymbol;
        if (Allocators.IsHeap(_model.GetTypeInfo(allocatorOriginal).Type))
        {
            // new(heap) C(args): a GC object, whatever allocator is in scope (an owned class is still dropped).
            if (_facts.IsNativeClass(type))
            {
                Report(KeenDiagnostics.KEEN010_NotArenaClass, node,
                    $"'{type!.Name}' is a struct in native memory (it is allocated from a NativeArena elsewhere), so it can't come from the heap.");
            }

            return ((ExpressionSyntax)Visit(creation)!).WithTriviaFrom(node);
        }

        string? error = null;
        if (!Allocators.ServesObjects(_model.GetTypeInfo(allocatorOriginal).Type))
        {
            error = $"'{allocatorOriginal}' doesn't serve objects: an Arena does.";
        }
        else if (!_facts.IsKeenClassDeclaration(type))
        {
            error = $"Only an owned class declared in a .ks file can come from an allocator; '{type?.ToDisplayString() ?? creation.ToString()}' is not one.";
        }
        else if (creation.Initializer is not null)
        {
            error = "'new(allocator)' can't take an object initializer: set the members in the constructor.";
        }

        if (error is not null)
        {
            Report(KeenDiagnostics.KEEN001_Syntax, node, error);
            return ((ExpressionSyntax)Visit(creation)!).WithTriviaFrom(node);
        }

        var allocator = ((ExpressionSyntax)Visit(allocatorOriginal)!).WithoutTrivia();
        var backing = Allocators.BackingOf(_model.GetTypeInfo(allocatorOriginal).Type);
        return LowerArenaNew(creation, type!, allocator, node, backing) ?? ((ExpressionSyntax)Visit(creation)!).WithTriviaFrom(node);
    }

    /// <summary>
    /// <c>global::N.C.__KeenNew(ref allocator, args)</c> for an arena class; KEEN010 (and null) for an owned class that
    /// can't come from an arena, which only an explicit <c>new(x) C(...)</c> asks for.
    /// </summary>
    private ExpressionSyntax? LowerArenaNew(BaseObjectCreationExpressionSyntax creation, INamedTypeSymbol type, ExpressionSyntax allocator, SyntaxNode mapNode, Backings backing)
    {
        if (!_facts.IsArenaClass(type))
        {
            var reason = _facts.WhyNotArenaClass(type) ?? $"'{type.Name}' isn't an arena class";
            Report(KeenDiagnostics.KEEN010_NotArenaClass, mapNode,
                $"'{type.Name}' can't come from an arena: {reason}. An arena frees its objects all at once, without dropping them, and hands them out again. Drop 'new(...)' to allocate it from the heap.");
            return null;
        }

        // (No backing: a 'uses allocator' method no call gives an allocator; KEEN009 is reported at those calls.)
        var expected = _facts.IsNativeClass(type) ? Backings.Native : Backings.Managed;
        if (backing != Backings.None && backing != expected)
        {
            Report(KeenDiagnostics.KEEN010_NotArenaClass, mapNode, expected == Backings.Native
                ? $"'{type.Name}' is a struct in native memory (it is allocated from a NativeArena elsewhere), and the allocator here serves managed objects."
                : $"'{type.Name}' is a managed object (it is allocated from an Arena elsewhere), and the allocator here is a NativeArena.");
            return null;
        }

        var arguments = creation.ArgumentList is null ? ArgumentList() : (ArgumentListSyntax)Visit(creation.ArgumentList)!;
        var call = InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, ParseTypeName(FullName(type)), IdentifierName(NewName)),
            PrependArgument(arguments, RefArgument(allocator)));
        return MapLike(call, mapNode).WithTriviaFrom(mapNode);
    }

    private static string FullName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static ArgumentSyntax RefArgument(ExpressionSyntax expression)
        => Argument(null, Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space), expression.WithoutTrivia());

    /// <summary><paramref name="list"/> with <paramref name="argument"/> inserted at <paramref name="index"/>, separated by ", ".</summary>
    private static ArgumentListSyntax PrependArgument(ArgumentListSyntax list, ArgumentSyntax argument, int index = 0)
    {
        var arguments = list.Arguments.ToList();
        var separators = list.Arguments.GetSeparators().ToList();
        arguments.Insert(index, argument);
        separators.Insert(System.Math.Min(index, separators.Count), Token(SyntaxKind.CommaToken).WithTrailingTrivia(Space));
        return list.WithArguments(SeparatedList(arguments, separators.Take(arguments.Count - 1)));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // uses allocator
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A call to a <c>uses allocator</c> method passes the caller's allocator first: <c>M(ref __keenAlloc0, args)</c>.
    /// KEEN009 when there is no allocator at the call.
    /// </summary>
    private ExpressionSyntax AddCallerAllocator(InvocationExpressionSyntax original, ExpressionSyntax visited)
    {
        if (visited is not InvocationExpressionSyntax call
            || _model.GetSymbolInfo(original).Symbol is not IMethodSymbol method
            || !Allocators.UsesAllocator(method))
        {
            return visited;
        }

        if (Allocators.ResolveObjectAllocator(original, _model) is not { } allocator)
        {
            Report(KeenDiagnostics.KEEN009_NoAllocator, original,
                $"'{method.Name}' uses its caller's allocator, and there is none here. Declare one before the call ('using new Arena();'), or mark the calling method 'uses allocator'.");
            return visited;
        }

        // An extension method called as a static method takes its receiver first.
        var index = method.ReducedFrom is null && method.IsExtensionMethod ? 1 : 0;
        var lowered = call.WithArgumentList(PrependArgument(call.ArgumentList, RefArgument(ParseExpression(allocator.Expression)), index));

        // Explicit type arguments: the allocator's type is the last one.
        var name = call.Expression switch
        {
            GenericNameSyntax generic => generic,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax generic } => generic,
            MemberBindingExpressionSyntax { Name: GenericNameSyntax generic } => generic,
            _ => null,
        };
        if (name is not null)
        {
            var types = name.TypeArgumentList;
            var withAllocator = name.WithTypeArgumentList(types.WithArguments(SeparatedList(
                [.. types.Arguments, ParseTypeName(allocator.TypeText)],
                [.. types.Arguments.GetSeparators(), Token(SyntaxKind.CommaToken).WithTrailingTrivia(Space)])));
            lowered = lowered.ReplaceNode(lowered.DescendantNodes().OfType<GenericNameSyntax>().First(g => g.IsEquivalentTo(name)), withAllocator);
        }

        return MapLike(lowered, original);
    }

    /// <summary>
    /// A <c>uses allocator</c> method or local function: the marker attribute goes, and it gets the hidden type parameter
    /// <c>__TKeenAlloc</c> (constrained to <c>struct, IObjectAllocator</c>) and the hidden first parameter
    /// <c>ref __TKeenAlloc __keenAlloc</c>, after <c>this</c> on an extension method.
    /// </summary>
    private (TypeParameterListSyntax TypeParameters, ParameterListSyntax Parameters, SyntaxList<TypeParameterConstraintClauseSyntax> Constraints)
        UsesAllocatorSignature(SyntaxToken identifier, TypeParameterListSyntax? typeParameters, ParameterListSyntax parameters, SyntaxList<TypeParameterConstraintClauseSyntax> constraints, bool isExtension, IMethodSymbol? symbol)
    {
        // The allocator's interface: native when its callers give it a NativeArena.
        var backings = symbol is null ? Backings.None : _facts.CallerBackings(symbol);
        if (backings == (Backings.Managed | Backings.Native))
        {
            _diagnostics.Add(Diagnostic.Create(KeenDiagnostics.KEEN010_NotArenaClass, _source.ToOriginalLocation(identifier.Span),
                $"'{identifier.ValueText}' uses its caller's allocator, and its callers give it both an Arena and a NativeArena: the classes it allocates have one representation, an object or a native struct."));
        }

        var allocatorInterface = backings == Backings.Native ? Allocators.NativeAllocatorInterface : Allocators.ObjectAllocatorInterface;
        var hiddenType = TypeParameter(Allocators.HiddenTypeParameter);
        typeParameters = typeParameters is null
            ? TypeParameterList(SingletonSeparatedList(hiddenType))
            : typeParameters.WithParameters(SeparatedList(
                [.. typeParameters.Parameters, hiddenType],
                [.. typeParameters.Parameters.GetSeparators(), Token(SyntaxKind.CommaToken).WithTrailingTrivia(Space)]));

        var hidden = Parameter(Identifier(Allocators.HiddenParameter))
            .WithModifiers(TokenList(Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space)))
            .WithType(IdentifierName(Allocators.HiddenTypeParameter).WithTrailingTrivia(Space));
        var list = parameters.Parameters.ToList();
        var separators = parameters.Parameters.GetSeparators().ToList();
        var index = isExtension ? 1 : 0;
        list.Insert(index, hidden);
        separators.Insert(System.Math.Min(index, separators.Count), Token(SyntaxKind.CommaToken).WithTrailingTrivia(Space));
        var close = parameters.CloseParenToken;
        parameters = parameters
            .WithParameters(SeparatedList(list, separators.Take(list.Count - 1)))
            .WithCloseParenToken(close.WithTrailingTrivia(Space));

        var clause = ((MethodDeclarationSyntax)ParseMemberDeclaration(
            "void M() where " + Allocators.HiddenTypeParameter + " : struct, " + allocatorInterface + " { }")!).ConstraintClauses[0];
        if (constraints.Count == 0)
        {
            clause = clause.WithTrailingTrivia(close.TrailingTrivia);
        }
        else
        {
            var last = constraints[^1];
            constraints = constraints.Replace(last, last.WithTrailingTrivia(Space));
            clause = clause.WithTrailingTrivia(last.GetTrailingTrivia());
        }

        var (line, column) = Position(identifier.SpanStart);
        return (MapTo(typeParameters, line, column), MapTo(parameters, line, column), constraints.Add(MapTo(clause, line, column)));
    }

    private MethodDeclarationSyntax LowerUsesAllocatorMethod(MethodDeclarationSyntax node, MethodDeclarationSyntax visited, IMethodSymbol symbol)
    {
        visited = RemoveMarkerAttribute(visited, Desugarer.UsesAllocatorAttributeName);
        var (types, parameters, constraints) = UsesAllocatorSignature(node.Identifier, visited.TypeParameterList, visited.ParameterList, visited.ConstraintClauses, symbol.IsExtensionMethod, symbol);
        visited = visited.WithTypeParameterList(types).WithParameterList(parameters).WithConstraintClauses(constraints);

        // Its result comes from the caller's arena, and lives as long as it (Patina checks the caller, PAT032).
        return symbol.ReturnsVoid ? visited : AddAttribute(visited, RegionOfAllocator);
    }

    /// <summary><c>[return: RegionOf("__keenAlloc")]</c>: the result lives in the region of the hidden allocator parameter.</summary>
    private const string RegionOfAllocator = "return: global::Patina.RegionOf(\"" + Allocators.HiddenParameter + "\")";

    /// <summary>
    /// A constructor's parameter list for <c>__KeenNew</c>: a parameter the constructor keeps in the new object
    /// (<c>[StoredIn]</c>) is kept in an object from the allocator's region.
    /// </summary>
    private static string NewParameter(string parameter)
        => parameter.Replace("[global::Patina.StoredIn]", "[global::Patina.StoredIn(\"" + Allocators.HiddenParameter + "\")]", System.StringComparison.Ordinal);

    private LocalFunctionStatementSyntax LowerUsesAllocatorFunction(LocalFunctionStatementSyntax node, LocalFunctionStatementSyntax visited, IMethodSymbol symbol)
    {
        visited = RemoveMarkerAttribute(visited, Desugarer.UsesAllocatorAttributeName);
        var (types, parameters, constraints) = UsesAllocatorSignature(node.Identifier, visited.TypeParameterList, visited.ParameterList, visited.ConstraintClauses, isExtension: false, symbol);
        return visited.WithTypeParameterList(types).WithParameterList(parameters).WithConstraintClauses(constraints);
    }

    /// <summary>Removes the attribute list holding <c>[global::name]</c>, keeping its leading trivia on what follows.</summary>
    private static T RemoveMarkerAttribute<T>(T node, string name)
        where T : SyntaxNode
    {
        var lists = node switch
        {
            MemberDeclarationSyntax member => member.AttributeLists,
            LocalFunctionStatementSyntax function => function.AttributeLists,
            _ => default,
        };
        var list = lists.FirstOrDefault(l => l.Attributes.Any(a => a.Name.ToString().EndsWith(name, System.StringComparison.Ordinal)));
        if (list is null)
        {
            return node;
        }

        var leading = list.GetLeadingTrivia();
        var index = lists.IndexOf(list);
        SyntaxNode without = node switch
        {
            MemberDeclarationSyntax member => member.WithAttributeLists(lists.RemoveAt(index)),
            LocalFunctionStatementSyntax function => function.WithAttributeLists(lists.RemoveAt(index)),
            _ => node,
        };

        // The desugarer put the marker first, so what followed it starts the declaration now and takes its place on the line.
        if (index != 0)
        {
            return (T)without;
        }

        var first = without.GetFirstToken();
        return (T)without.ReplaceToken(first, first.WithLeadingTrivia(leading));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Arena classes
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// An arena class gets what an arena needs to hand out its objects again: <c>IArenaObject&lt;C&gt;</c> with a blank
    /// constructor, and for each constructor <c>__KeenInit(args)</c> (the fields the constructor doesn't set first reset to
    /// their initializers or defaults, then the constructor body, then <c>return this</c>) and the static
    /// <c>__KeenNew(ref alloc, args)</c> that <c>new C(args)</c> from an allocator lowers to.
    /// </summary>
    private TypeDeclarationSyntax LowerArenaClass(ClassDeclarationSyntax node, TypeDeclarationSyntax visited)
    {
        var symbol = _model.GetDeclaredSymbol(node);
        if (symbol is null || !_facts.IsArenaClass(symbol) || symbol.DeclaringSyntaxReferences[0].GetSyntax() != node)
        {
            return visited;
        }

        var full = FullName(symbol);
        var nl = _newLine;
        var indent = IndentOf(node.CloseBraceToken) + "    ";
        var (line, column) = Position(node.Identifier.SpanStart);
        var fields = ResettableFields(symbol);
        var members = new List<MemberDeclarationSyntax>();

        // The blank object: every field set to default, which also keeps the nullable analysis quiet.
        var blank =
            indent + "/// <summary>A blank object for an arena to hold (written by the Keen# compiler); <c>" + InitName + "</c> sets its fields each time the arena hands it out.</summary>" + nl +
            indent + "private " + node.Identifier.ValueText + "(global::KeenSharp.ArenaObjectTag _)" + nl +
            indent + "{" + nl +
            string.Concat(fields.Select(f => indent + "    this." + Escape(f.Name) + " = default!;" + nl)) +
            indent + "}" + nl;
        members.Add(ParseMemberDeclaration(blank)!);
        members.Add(ParseMemberDeclaration(
            nl + indent + "static " + full + " global::KeenSharp.IArenaObject<" + full + ">.CreateForArena() => new(default(global::KeenSharp.ArenaObjectTag));" + nl)!);

        if (_arenaChecks)
        {
            // The debug check: the arena's generation when it handed the object out, checked at every member access.
            var name = node.Identifier.ValueText;
            members.Add(ParseMemberDeclaration(
                nl + indent + "/// <summary>The generation of the arena this object came from (the debug check, written by the Keen# compiler).</summary>" + nl +
                indent + "private global::KeenSharp.ArenaGeneration " + GenerationField + ";" + nl)!);
            members.Add(ParseMemberDeclaration(
                nl + indent + "private " + full + " " + StampName + "(global::KeenSharp.ArenaGeneration generation)" + nl +
                indent + "{" + nl +
                indent + "    this." + GenerationField + " = generation;" + nl +
                indent + "    return this;" + nl +
                indent + "}" + nl)!);
            members.Add(ParseMemberDeclaration(
                nl + indent + "/// <summary><paramref name=\"value\"/>, after checking that its arena hasn't been reset or disposed since it was handed out (the debug check, written by the Keen# compiler).</summary>" + nl +
                indent + "[return: global::System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(value))]" + nl +
                indent + "internal static " + full + "? " + LiveName + "([global::Patina.Borrowed] " + full + "? value)" + nl +
                indent + "{" + nl +
                indent + "    value?." + GenerationField + ".ThrowIfStale(\"" + name + "\");" + nl +
                indent + "    return value;" + nl +
                indent + "}" + nl)!);
        }

        var constructors = node.Members.OfType<ConstructorDeclarationSyntax>().Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword)).ToList();
        if (constructors.Count == 0)
        {
            members.AddRange(InitAndNew(symbol, null, null, fields, indent));
        }

        foreach (var constructor in constructors)
        {
            var visitedConstructor = (ConstructorDeclarationSyntax)visited.Members[node.Members.IndexOf(constructor)];
            members.AddRange(InitAndNew(symbol, constructor, visitedConstructor, fields, indent));
        }

        visited = AddBaseType(node, visited, "global::KeenSharp.IArenaObject<" + full + ">");
        visited = AddAttribute(visited, "global::Patina.ArenaObject");
        return visited.WithMembers(visited.Members.AddRange(members.Select(m => MapTo(m, line, column))));
    }

    /// <summary>The instance fields and settable auto-properties a reused object resets, in declaration order.</summary>
    private static List<ISymbol> ResettableFields(INamedTypeSymbol type)
        => [.. type.GetMembers().OfType<IFieldSymbol>()
            .Where(f => !f.IsStatic && !f.IsConst)
            .Select(f => f.AssociatedSymbol is IPropertySymbol property ? (ISymbol)property : f)];

    /// <summary><c>__KeenInit</c> and <c>__KeenNew</c> for one constructor (or the implicit one, when both are null).</summary>
    private IEnumerable<MemberDeclarationSyntax> InitAndNew(
        INamedTypeSymbol type, ConstructorDeclarationSyntax? original, ConstructorDeclarationSyntax? visited, List<ISymbol> fields, string indent)
    {
        var nl = _newLine;
        var full = FullName(type);
        var parameters = visited?.ParameterList.Parameters.Select(p => p.WithoutTrivia().ToString()).ToList() ?? [];
        var arguments = visited?.ParameterList.Parameters
            .Select(p => string.Concat(p.Modifiers.Where(m => m.Kind() is SyntaxKind.RefKeyword or SyntaxKind.OutKeyword or SyntaxKind.InKeyword).Select(m => m.Text + " ")) + p.Identifier.Text)
            .ToList() ?? [];
        var access = visited is null
            ? (type.DeclaredAccessibility == Accessibility.Public ? "public" : "internal")
            : string.Join(" ", visited.Modifiers.Where(m => m.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword or SyntaxKind.ProtectedKeyword or SyntaxKind.PrivateKeyword or SyntaxKind.FileKeyword).Select(m => m.Text));
        if (access.Length == 0)
        {
            access = "private";
        }

        var unsafeModifier = visited is not null && visited.Modifiers.Any(SyntaxKind.UnsafeKeyword) ? "unsafe " : string.Empty;

        // The body: reset what the constructor doesn't set first (unless it chains to another constructor, which does),
        // then the constructor's own statements.
        var statements = new List<StatementSyntax>();
        var bodyIndent = indent + "    ";
        if (original?.Initializer is { } chained && chained.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword))
        {
            var chainArguments = (ArgumentListSyntax)visited!.Initializer!.ArgumentList;
            statements.Add(ParseStatement(bodyIndent + "this." + InitName + chainArguments.WithoutTrivia().ToString() + ";" + nl));
        }
        else
        {
            var assignedFirst = AssignedFirst(original, type);
            foreach (var field in fields.Where(f => !assignedFirst.Contains(f)))
            {
                statements.Add(ParseStatement(bodyIndent + "this." + Escape(field.Name) + " = " + (InitializerText(field) ?? "default!") + ";" + nl));
            }
        }

        var endReachable = true;
        if (visited?.Body is { } body)
        {
            statements.AddRange(body.Statements.Select(s => (StatementSyntax)new ReturnThisRewriter().Visit(s)!));
            if (original!.Body is { Statements.Count: > 0 } originalBody)
            {
                endReachable = _model.AnalyzeControlFlow(originalBody.Statements[0], originalBody.Statements[^1]) is not { Succeeded: true, EndPointIsReachable: false };
            }
        }
        else if (visited?.ExpressionBody is { } arrow)
        {
            statements.Add(ExpressionStatement(arrow.Expression.WithoutTrivia()).WithLeadingTrivia(Whitespace(bodyIndent)).WithTrailingTrivia(EndOfLine(nl)));
        }

        if (endReachable)
        {
            statements.Add(ParseStatement(bodyIndent + "return this;" + nl));
        }

        var init = (MethodDeclarationSyntax)ParseMemberDeclaration(
            nl +
            indent + "/// <summary><c>new " + type.Name + "(...)</c> run on an object an arena hands out (written by the Keen# compiler): the fields the constructor doesn't set first are reset, then its body runs.</summary>" + nl +
            indent + "private " + unsafeModifier + full + " " + InitName + "(" + string.Join(", ", parameters) + ")" + nl +
            indent + "{" + nl +
            indent + "}" + nl)!;
        yield return init.WithBody(init.Body!.WithStatements(List(statements)));

        yield return ParseMemberDeclaration(
            nl +
            indent + "/// <summary><c>new " + type.Name + "(...)</c> from an allocator (written by the Keen# compiler): an object from <paramref name=\"" + Allocators.HiddenParameter + "\"/>, then the constructor body.</summary>" + nl +
            indent + "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]" + nl +
            indent + "[" + RegionOfAllocator + "]" + nl +
            indent + access + " static " + unsafeModifier + full + " " + NewName + "<" + Allocators.HiddenTypeParameter + ">(ref " + Allocators.HiddenTypeParameter + " " + Allocators.HiddenParameter
                + string.Concat(parameters.Select(p => ", " + NewParameter(p))) + ")" + nl +
            indent + "    where " + Allocators.HiddenTypeParameter + " : struct, " + Allocators.ObjectAllocatorInterface + nl +
            indent + "    => " + Allocators.HiddenParameter + ".NewObject<" + full + ">()."
                + (_arenaChecks ? StampName + "(" + Allocators.HiddenParameter + ".Generation)." : string.Empty)
                + InitName + "(" + string.Join(", ", arguments) + ");" + nl)!;
    }

    /// <summary>
    /// The fields a constructor sets before anything can read them: its leading <c>this.f = value;</c> (or <c>f = value;</c>)
    /// statements whose values don't touch the object. A reused object needn't reset those first.
    /// </summary>
    private HashSet<ISymbol> AssignedFirst(ConstructorDeclarationSyntax? constructor, INamedTypeSymbol type)
    {
        var assigned = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        IEnumerable<ExpressionSyntax> leading = constructor switch
        {
            { Body: { } body } => body.Statements.TakeWhile(s => s is ExpressionStatementSyntax).Select(s => ((ExpressionStatementSyntax)s).Expression),
            { ExpressionBody: { } arrow } => [arrow.Expression],
            _ => [],
        };

        foreach (var expression in leading)
        {
            if (expression is not AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } assignment
                || assignment.Left is not (IdentifierNameSyntax or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax })
                || _model.GetSymbolInfo(assignment.Left).Symbol is not { IsStatic: false } target
                || !SymbolEqualityComparer.Default.Equals(target.ContainingType, type)
                || target is not (IFieldSymbol or IPropertySymbol)
                || TouchesInstance(assignment.Right, type))
            {
                break;
            }

            assigned.Add(target is IFieldSymbol { AssociatedSymbol: IPropertySymbol property } ? property : target.OriginalDefinition);
        }

        return assigned;
    }

    /// <summary>Whether <paramref name="expression"/> could read the object under construction.</summary>
    private bool TouchesInstance(ExpressionSyntax expression, INamedTypeSymbol type)
        => expression.DescendantNodesAndSelf().Any(n => n switch
        {
            ThisExpressionSyntax or BaseExpressionSyntax => true,
            SimpleNameSyntax name => _model.GetSymbolInfo(name).Symbol is { IsStatic: false } symbol
                && symbol is IFieldSymbol or IPropertySymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary } or IEventSymbol
                && SymbolEqualityComparer.Default.Equals(symbol.ContainingType, type),
            _ => false,
        });

    /// <summary>The initializer of a field or auto-property, as written, or null.</summary>
    private static string? InitializerText(ISymbol field)
        => field.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).FirstOrDefault() switch
        {
            VariableDeclaratorSyntax { Initializer.Value: { } value } => value.WithoutTrivia().ToString(),
            PropertyDeclarationSyntax { Initializer.Value: { } value } => value.WithoutTrivia().ToString(),
            _ => null,
        };

    /// <summary><c>return;</c> becomes <c>return this;</c>, outside lambdas and local functions.</summary>
    private sealed class ReturnThisRewriter : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
            => node.Expression is null
                ? node.WithReturnKeyword(node.ReturnKeyword.WithTrailingTrivia(Space)).WithExpression(ThisExpression())
                : node;

        public override SyntaxNode? VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node) => node;

        public override SyntaxNode? VisitSimpleLambdaExpression(SimpleLambdaExpressionSyntax node) => node;

        public override SyntaxNode? VisitAnonymousMethodExpression(AnonymousMethodExpressionSyntax node) => node;

        public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node) => node;
    }

    /// <summary>Adds <paramref name="typeText"/> to the type's base list (creating one when there is none).</summary>
    private TypeDeclarationSyntax AddBaseType(TypeDeclarationSyntax original, TypeDeclarationSyntax visited, string typeText)
    {
        var (line, column) = Position(original.Identifier.SpanStart);
        var added = MapTo(SimpleBaseType(ParseTypeName(typeText)), line, column);
        if (visited.BaseList is { } baseList)
        {
            var last = baseList.Types.Last();
            var types = baseList.Types
                .Replace(last, last.WithTrailingTrivia())
                .Add(added.WithLeadingTrivia(Space).WithTrailingTrivia(last.GetTrailingTrivia()));
            return visited.WithBaseList(baseList.WithTypes(types));
        }

        var header = visited.ParameterList?.CloseParenToken ?? visited.TypeParameterList?.GreaterThanToken ?? visited.Identifier;
        var trailing = header.TrailingTrivia;
        var updated = visited.ReplaceToken(header, header.WithTrailingTrivia(Space));
        var colon = MapTo(Token(SyntaxKind.ColonToken).WithTrailingTrivia(Space), line, column);
        return updated.WithBaseList(BaseList(colon, SingletonSeparatedList<BaseTypeSyntax>(added.WithTrailingTrivia(trailing))));
    }

    /// <summary>An instance field of an arena class loses <c>readonly</c>: <c>__KeenInit</c> sets it on a reused object.</summary>
    private bool IsArenaClassField(IFieldSymbol field) => !field.IsStatic && !field.IsConst && _facts.IsArenaClass(field.ContainingType);

    // ---------------------------------------------------------------------------------------------------------------
    // Hoisting block arenas out of loops
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitForStatement(ForStatementSyntax node)
    {
        PlanHoisting(node);
        return Hoist(node, (StatementSyntax)base.VisitForStatement(node)!);
    }

    public override SyntaxNode? VisitForEachStatement(ForEachStatementSyntax node)
    {
        PlanHoisting(node);
        return Hoist(node, (StatementSyntax)base.VisitForEachStatement(node)!);
    }

    public override SyntaxNode? VisitForEachVariableStatement(ForEachVariableStatementSyntax node)
    {
        PlanHoisting(node);
        return Hoist(node, (StatementSyntax)base.VisitForEachVariableStatement(node)!);
    }

    public override SyntaxNode? VisitWhileStatement(WhileStatementSyntax node)
    {
        PlanHoisting(node);
        return Hoist(node, (StatementSyntax)base.VisitWhileStatement(node)!);
    }

    public override SyntaxNode? VisitDoStatement(DoStatementSyntax node)
    {
        PlanHoisting(node);
        return Hoist(node, (StatementSyntax)base.VisitDoStatement(node)!);
    }

    private static StatementSyntax? LoopBody(SyntaxNode node) => node switch
    {
        ForStatementSyntax f => f.Statement,
        CommonForEachStatementSyntax f => f.Statement,
        WhileStatementSyntax w => w.Statement,
        DoStatementSyntax d => d.Statement,
        _ => null,
    };

    private static bool IsFunctionBoundary(SyntaxNode node)
        => node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or BaseMethodDeclarationSyntax or AccessorDeclarationSyntax
            or BaseTypeDeclarationSyntax or GlobalStatementSyntax;

    /// <summary>The loops enclosing <paramref name="node"/> in its function, innermost first.</summary>
    private static IEnumerable<StatementSyntax> EnclosingLoops(SyntaxNode node)
    {
        for (var parent = node.Parent; parent is not null && !IsFunctionBoundary(parent); parent = parent.Parent)
        {
            if (LoopBody(parent) is not null)
            {
                yield return (StatementSyntax)parent;
            }
        }
    }

    /// <summary>
    /// At the outermost loop of a function: finds the unnamed block allocators that start a loop body inside it and have
    /// a <c>Reset()</c>, and decides where each goes: before the outermost enclosing loop its initializer doesn't depend on.
    /// </summary>
    private void PlanHoisting(StatementSyntax loop)
    {
        if (EnclosingLoops(loop).Any())
        {
            return;
        }

        var loops = loop.DescendantNodesAndSelf(n => !(n != loop && IsFunctionBoundary(n))).Where(n => LoopBody(n) is not null);
        foreach (var inner in loops)
        {
            if (LoopBody(inner) is not BlockSyntax { Statements: [LocalDeclarationStatementSyntax declaration, ..] } || !IsHoistable(declaration))
            {
                continue;
            }

            // Out through the enclosing loops while none of them declares something the initializer uses.
            var used = declaration.Declaration.Variables[0].Initializer!.Value.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                .Select(i => _model.GetSymbolInfo(i).Symbol)
                .Where(s => s is ILocalSymbol or IParameterSymbol)
                .SelectMany(s => s!.DeclaringSyntaxReferences.Select(r => r.Span))
                .ToList();
            var target = (StatementSyntax)inner;
            foreach (var candidate in new[] { (StatementSyntax)inner }.Concat(EnclosingLoops(inner)))
            {
                if (used.Any(span => candidate.Span.Contains(span)))
                {
                    break;
                }

                target = candidate;
            }

            if (!_hoistTargets.TryGetValue(target, out var list))
            {
                _hoistTargets[target] = list = [];
            }

            list.Add(declaration);
            _hoisted.Add(declaration);
        }
    }

    /// <summary>An unnamed block allocator (<c>using new Arena();</c>) whose type can be reset: hoistable out of a loop.</summary>
    private bool IsHoistable(LocalDeclarationStatementSyntax declaration)
        => Allocators.IsAllocatorDeclaration(declaration, _model)
            && declaration.Declaration.Variables is [{ Initializer: not null } variable]
            && Allocators.IsUnnamed(variable.Identifier.ValueText)
            && _model.GetTypeInfo(declaration.Declaration.Type).Type is { } type
            && type.GetMembers("Reset").OfType<IMethodSymbol>().Any(m => !m.IsStatic && m.Parameters.Length == 0 && m.DeclaredAccessibility == Accessibility.Public);

    /// <summary>
    /// A loop that block allocators were hoisted to: <c>{ var a = new Arena(); try { loop } finally { a.Dispose(); } }</c>,
    /// one level per allocator.
    /// </summary>
    private StatementSyntax Hoist(StatementSyntax original, StatementSyntax visited)
    {
        if (!_hoistTargets.TryGetValue(original, out var declarations))
        {
            return visited;
        }

        var nl = _newLine;
        var indent = IndentOf(original.GetFirstToken());
        var (endLine, endColumn) = Position(original.GetLastToken().SpanStart);
        var site = new DropSite(endLine, endColumn, indent);
        StatementSyntax result = visited.WithLeadingTrivia(Whitespace(indent)).WithTrailingTrivia(EndOfLine(nl));
        for (var i = declarations.Count - 1; i >= 0; i--)
        {
            var declaration = declarations[i];
            var variable = declaration.Declaration.Variables[0];
            var name = Escape(variable.Identifier.ValueText);
            var initializer = ((ExpressionSyntax)Visit(variable.Initializer!.Value)!).WithoutTrivia();
            var local = (LocalDeclarationStatementSyntax)ParseStatement(indent + "var " + name + " = __INIT;" + nl);
            local = local.ReplaceNode(Placeholder(local, "__INIT"), initializer);
            local = MapLike(local, declaration);
            var type = _model.GetTypeInfo(declaration.Declaration.Type).Type;
            var drop = name + (type is not null && OwnershipFacts.IsNullable(type) ? "?" : string.Empty) + ".Dispose();";
            var block = (BlockSyntax)ParseStatement(indent + "{" + nl + indent + "}" + nl);
            block = block.ReplaceTokens([block.OpenBraceToken, block.CloseBraceToken], (_, t) => t.WithAdditionalAnnotations(StartsLine));
            result = block.WithStatements(List<StatementSyntax>([local, TryFinally([result], [drop], site)]));
        }

        // The loop's comments go before the block that now holds it.
        return result.WithLeadingTrivia(visited.GetLeadingTrivia()).WithTrailingTrivia(visited.GetTrailingTrivia());
    }

    /// <summary>
    /// The body of a loop whose leading block allocator was hoisted: the rest of the body, then the allocator's
    /// <c>Reset()</c> in a <c>finally</c>, so it runs on every way out of the iteration (<c>continue</c> and <c>break</c>
    /// included).
    /// </summary>
    private List<StatementSyntax>? LowerHoistedBody(IReadOnlyList<StatementSyntax> statements, DropSite site)
    {
        if (statements is not [LocalDeclarationStatementSyntax declaration, ..] || !_hoisted.Contains(declaration))
        {
            return null;
        }

        var rest = LowerStatements(statements, 1, site);
        var name = Escape(declaration.Declaration.Variables[0].Identifier.ValueText);
        return [TryFinally(rest, [name + ".Reset();"], site)];
    }
}
