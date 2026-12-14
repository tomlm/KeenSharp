using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace KeenSharp.Compiler;

/// <summary>
/// Milestone 2, phase 3 (docs/milestone2.md): owned classes allocated from an allocator, always named with <c>new(x)</c>.
/// <list type="bullet">
///   <item><c>new(arena) C(args)</c> of an arena class (<see cref="OwnershipFacts.IsArenaClass"/>) lowers to
///   <c>C.__KeenNew(ref arena, args)</c>: an object from the arena, with the constructor body run on it
///   (<c>__KeenInit</c>). The class gets <c>IArenaObject&lt;C&gt;</c>, a blank constructor for the arena, and an
///   <c>__KeenInit</c>/<c>__KeenNew</c> pair per constructor. The arena may be a concrete <c>Arena</c> or <c>NativeArena</c>,
///   or a type parameter constrained to <c>IArena</c> (<c>ref TArena arena</c>), which CoreCLR specializes per arena.</item>
///   <item><c>new(pool) C(args)</c> of a pooled class (<see cref="OwnershipFacts.IsPooledClass"/>) lowers the same way
///   from an <c>InstancePool&lt;C&gt;</c>; the class stays owned, and its drop returns it to the pool.</item>
///   <item>Hoisting: an arena declared by the first statement of a loop body (<c>var arena = new Arena();</c>) and used
///   only to allocate from, call methods on and pass by <c>ref</c>, becomes one arena before the outermost loop it can be
///   hoisted out of, reset at the end of every iteration of its own loop.</item>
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
    // new(x) C(args)
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
    {
        CheckHeapCreation(node);
        return base.VisitObjectCreationExpression(node);
    }

    public override SyntaxNode? VisitImplicitObjectCreationExpression(ImplicitObjectCreationExpressionSyntax node)
    {
        CheckHeapCreation(node);
        return base.VisitImplicitObjectCreationExpression(node);
    }

    /// <summary>
    /// Plain <c>new C(args)</c> is the GC heap, as in C#. A native class has no heap form (it is a struct in native memory
    /// everywhere), so it needs <c>new(arena)</c>: KEEN010.
    /// </summary>
    private void CheckHeapCreation(BaseObjectCreationExpressionSyntax node)
    {
        if (!Allocators.IsInNewObjectIn(node) && _model.GetTypeInfo(node).Type is INamedTypeSymbol type && _facts.IsNativeClass(type))
        {
            Report(KeenDiagnostics.KEEN010_NotArenaClass, node,
                $"'{type.Name}' is a struct in native memory (it is allocated from a NativeArena elsewhere), so every allocation of it names the arena: 'new(arena) {type.Name}(...)'.");
        }
    }

    /// <summary><c>new(x) C(args)</c>: the object from the arena or object pool <c>x</c>.</summary>
    private SyntaxNode LowerNewObjectIn(InvocationExpressionSyntax node)
    {
        var allocatorOriginal = Allocators.AllocatorOf(node);
        var creation = (BaseObjectCreationExpressionSyntax)node.ArgumentList.Arguments[1].Expression;
        var type = _model.GetTypeInfo(creation).Type as INamedTypeSymbol;
        var allocatorType = _model.GetTypeInfo(allocatorOriginal).Type;
        var kind = Allocators.KindOf(allocatorType);

        string? error = null;
        if (kind is not (AllocatorKind.Arena or AllocatorKind.InstancePool))
        {
            error = kind == AllocatorKind.BufferPool
                ? $"'{allocatorOriginal}' is a pool of buffers ('new({allocatorOriginal}) T[n]'); objects come from an arena (Arena, NativeArena) or an InstancePool<{type?.Name ?? "C"}>."
                : $"'{allocatorOriginal}' isn't an allocator: 'new(x) C(...)' takes an arena (Arena, NativeArena, or a 'ref TArena' parameter where TArena : struct, IArena) or an InstancePool<{type?.Name ?? "C"}>.";
        }
        else if (!_facts.IsKeenClassDeclaration(type))
        {
            error = $"Only an owned class declared in a .ks file can come from an allocator; '{type?.ToDisplayString() ?? creation.ToString()}' is not one.";
        }
        else if (creation.Initializer is not null)
        {
            error = "'new(allocator)' can't take an object initializer: set the members in the constructor.";
        }
        else if (kind == AllocatorKind.InstancePool && !SymbolEqualityComparer.Default.Equals(Allocators.ServedClass(allocatorType)?.OriginalDefinition, type!.OriginalDefinition))
        {
            error = $"'{allocatorOriginal}' is a pool of '{Allocators.ServedClass(allocatorType)?.Name}', not of '{type.Name}': use an InstancePool<{type.Name}>.";
        }

        if (error is not null)
        {
            Report(KeenDiagnostics.KEEN001_Syntax, node, error);
            return ((ExpressionSyntax)Visit(creation)!).WithTriviaFrom(node);
        }

        var allocator = ((ExpressionSyntax)Visit(allocatorOriginal)!).WithoutTrivia();
        var lowered = kind == AllocatorKind.Arena
            ? LowerArenaNew(creation, type!, allocator, node, _facts.BackingOf(allocatorType))
            : LowerPooledNew(creation, type!, allocator, node);
        return lowered ?? ((ExpressionSyntax)Visit(creation)!).WithTriviaFrom(node);
    }

    /// <summary>
    /// <c>global::N.C.__KeenNew(ref arena, args)</c> for an arena class; KEEN010 (and null) for an owned class that can't
    /// come from an arena, or one whose representation (object or native struct) doesn't match the arena's backing.
    /// </summary>
    private ExpressionSyntax? LowerArenaNew(BaseObjectCreationExpressionSyntax creation, INamedTypeSymbol type, ExpressionSyntax allocator, SyntaxNode mapNode, Backings backing)
    {
        if (!_facts.IsArenaClass(type))
        {
            var reason = _facts.WhyNotArenaClass(type) ?? $"'{type.Name}' isn't an arena class";
            Report(KeenDiagnostics.KEEN010_NotArenaClass, mapNode,
                $"'{type.Name}' can't come from an arena: {reason}. An arena frees its objects all at once, without dropping them, and hands them out again. Allocate it with plain 'new' (the heap), or from an InstancePool<{type.Name}>, whose objects are dropped one by one.");
            return null;
        }

        // (No backing: an arena type parameter no call gives an arena; the class's other allocations decide.)
        var expected = _facts.IsNativeClass(type) ? Backings.Native : Backings.Managed;
        if (backing != Backings.None && (backing & expected) == 0)
        {
            Report(KeenDiagnostics.KEEN010_NotArenaClass, mapNode, expected == Backings.Native
                ? $"'{type.Name}' is a struct in native memory (it is allocated from a NativeArena elsewhere), and the arena here serves managed objects."
                : $"'{type.Name}' is a managed object (it is allocated from an Arena elsewhere), and the arena here is a NativeArena.");
            return null;
        }

        return NewCall(creation, type, allocator, mapNode);
    }

    /// <summary><c>global::N.C.__KeenNew(ref pool, args)</c> for a pooled class; KEEN010 (and null) for one that can't be pooled.</summary>
    private ExpressionSyntax? LowerPooledNew(BaseObjectCreationExpressionSyntax creation, INamedTypeSymbol type, ExpressionSyntax allocator, SyntaxNode mapNode)
    {
        if (!_facts.IsPooledClass(type))
        {
            var reason = _facts.WhyNotPooledClass(type) ?? $"'{type.Name}' isn't a pooled class";
            Report(KeenDiagnostics.KEEN010_NotArenaClass, mapNode,
                $"'{type.Name}' can't come from a pool: {reason}. A pool hands its objects out again, running the constructor on a used one.");
            return null;
        }

        return NewCall(creation, type, allocator, mapNode);
    }

    private ExpressionSyntax NewCall(BaseObjectCreationExpressionSyntax creation, INamedTypeSymbol type, ExpressionSyntax allocator, SyntaxNode mapNode)
    {
        var arguments = creation.ArgumentList is null ? ArgumentList() : (ArgumentListSyntax)Visit(creation.ArgumentList)!;
        var call = InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, ParseTypeName(FullName(type)), IdentifierName(NewName)),
            PrependArgument(arguments, RefArgument(allocator)));
        return MapLike(call, mapNode).WithTriviaFrom(mapNode);
    }

    private static string FullName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static ArgumentSyntax RefArgument(ExpressionSyntax expression)
        => Argument(null, Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space), expression.WithoutTrivia());

    /// <summary><paramref name="list"/> with <paramref name="argument"/> first, separated by ", ".</summary>
    private static ArgumentListSyntax PrependArgument(ArgumentListSyntax list, ArgumentSyntax argument)
    {
        var arguments = list.Arguments.ToList();
        var separators = list.Arguments.GetSeparators().ToList();
        arguments.Insert(0, argument);
        separators.Insert(0, Token(SyntaxKind.CommaToken).WithTrailingTrivia(Space));
        return list.WithArguments(SeparatedList(arguments, separators.Take(arguments.Count - 1)));
    }

    /// <summary><c>[return: RegionOf("__keenAlloc")]</c>: the result lives in the region of the allocator <c>__KeenNew</c> takes.</summary>
    private const string RegionOfAllocator = "return: global::Patina.RegionOf(\"" + Allocators.AllocatorParameter + "\")";

    /// <summary>
    /// A constructor's parameter list for <c>__KeenNew</c>: a parameter the constructor keeps in the new object
    /// (<c>[StoredIn]</c>) is kept in an object from the allocator's region.
    /// </summary>
    private static string NewParameter(string parameter)
        => parameter.Replace("[global::Patina.StoredIn]", "[global::Patina.StoredIn(\"" + Allocators.AllocatorParameter + "\")]", System.StringComparison.Ordinal);

    /// <summary>
    /// A method returning an arena object (or a native class's handle) that takes arenas or arena objects as parameters:
    /// <c>[return: RegionOf(nameof(p))]</c> for each, so its result belongs to its caller's arena, as
    /// <c>new(arena) C(...)</c> in it makes it (Patina checks the caller, PAT032). Without the attribute Patina would tie
    /// the result to the arena-object arguments only, and a node from the arena parameter couldn't be returned.
    /// </summary>
    private MethodDeclarationSyntax AddResultRegion(MethodDeclarationSyntax visited, IMethodSymbol symbol)
    {
        var returned = symbol.ReturnType is IPointerTypeSymbol pointer ? pointer.PointedAtType : symbol.ReturnType;
        if (!_facts.IsArenaClass(returned)
            || symbol.GetReturnTypeAttributes().Any(a => a.AttributeClass?.Name == "RegionOfAttribute")
            || !symbol.Parameters.Any(p => Allocators.KindOf(p.Type) == AllocatorKind.Arena))
        {
            return visited;
        }

        var sources = symbol.Parameters
            .Where(p => Allocators.KindOf(p.Type) == AllocatorKind.Arena || (p.RefKind == RefKind.None && _facts.IsArenaClass(p.Type)))
            .Select(p => "return: global::Patina.RegionOf(\"" + p.Name + "\")")
            .ToList();
        if (!symbol.IsStatic && _facts.IsArenaClass(symbol.ContainingType))
        {
            sources.Add("return: global::Patina.RegionOf");
        }

        foreach (var source in sources)
        {
            visited = AddAttribute(visited, source);
        }

        return visited;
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

        members.AddRange(InitAndNewForEachConstructor(node, visited, symbol, fields, indent, pooled: false));
        visited = AddBaseType(node, visited, "global::KeenSharp.IArenaObject<" + full + ">");
        visited = AddAttribute(visited, "global::Patina.ArenaObject");
        return visited.WithMembers(visited.Members.AddRange(members.Select(m => MapTo(m, line, column))));
    }

    /// <summary>
    /// The <c>__KeenInit</c>/<c>__KeenNew</c> pair for each instance constructor (or the implicit one). A class with no
    /// constructor of its own also gets an explicit parameterless one, since the blank constructor would otherwise hide the
    /// implicit one that plain <c>new C()</c> (the heap) calls.
    /// </summary>
    private List<MemberDeclarationSyntax> InitAndNewForEachConstructor(
        ClassDeclarationSyntax node, TypeDeclarationSyntax visited, INamedTypeSymbol symbol, List<ISymbol> fields, string indent, bool pooled)
    {
        var members = new List<MemberDeclarationSyntax>();
        var constructors = node.Members.OfType<ConstructorDeclarationSyntax>().Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword)).ToList();
        if (constructors.Count == 0)
        {
            members.Add(ParseMemberDeclaration(
                _newLine + indent + "/// <summary>The implicit constructor, made explicit beside the compiler's blank one (written by the Keen# compiler).</summary>" + _newLine +
                indent + "public " + node.Identifier.ValueText + "()" + _newLine +
                indent + "{" + _newLine +
                indent + "}" + _newLine)!);
            members.AddRange(InitAndNew(symbol, null, null, fields, indent, pooled));
        }

        foreach (var constructor in constructors)
        {
            var visitedConstructor = (ConstructorDeclarationSyntax)visited.Members[node.Members.IndexOf(constructor)];
            members.AddRange(InitAndNew(symbol, constructor, visitedConstructor, fields, indent, pooled));
        }

        return members;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Pooled classes
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A pooled class gets what an <c>InstancePool&lt;C&gt;</c> needs to hand out its objects again:
    /// <c>IPoolObject&lt;C&gt;</c> with a blank constructor and the pool the object returns to, and per constructor the same
    /// <c>__KeenInit</c> an arena class gets, with a <c>__KeenNew(ref pool, args)</c> that takes the object from the pool.
    /// It stays an owned class: its drop (<see cref="AddOrExtendDispose"/>) runs its cleanup and then returns it.
    /// </summary>
    private TypeDeclarationSyntax LowerPooledClass(ClassDeclarationSyntax node, TypeDeclarationSyntax visited)
    {
        var symbol = _model.GetDeclaredSymbol(node);
        if (symbol is null || !_facts.IsPooledClass(symbol) || symbol.DeclaringSyntaxReferences[0].GetSyntax() != node)
        {
            return visited;
        }

        var full = FullName(symbol);
        var nl = _newLine;
        var indent = IndentOf(node.CloseBraceToken) + "    ";
        var (line, column) = Position(node.Identifier.SpanStart);
        var fields = ResettableFields(symbol);
        var members = new List<MemberDeclarationSyntax>
        {
            ParseMemberDeclaration(
                indent + "/// <summary>A blank object for a pool to hand out (written by the Keen# compiler); <c>" + InitName + "</c> sets its fields each time the pool hands it out.</summary>" + nl +
                indent + "private " + node.Identifier.ValueText + "(global::KeenSharp.ArenaObjectTag _)" + nl +
                indent + "{" + nl +
                string.Concat(fields.Select(f => indent + "    this." + Escape(f.Name) + " = default!;" + nl)) +
                indent + "}" + nl)!,
            ParseMemberDeclaration(
                nl + indent + "static " + full + " global::KeenSharp.IPoolObject<" + full + ">.CreateForPool() => new(default(global::KeenSharp.ArenaObjectTag));" + nl)!,
            ParseMemberDeclaration(
                nl + indent + "/// <summary>The pool this object goes back to when it drops (written by the Keen# compiler); null for an object from the heap.</summary>" + nl +
                indent + "private object? " + PoolHomeField + ";" + nl)!,
            ParseMemberDeclaration(
                nl + indent + "object? global::KeenSharp.IPoolObject<" + full + ">.PoolHome" + nl +
                indent + "{" + nl +
                indent + "    get => this." + PoolHomeField + ";" + nl +
                indent + "    set => this." + PoolHomeField + " = value;" + nl +
                indent + "}" + nl)!,
        };

        members.AddRange(InitAndNewForEachConstructor(node, visited, symbol, fields, indent, pooled: true));
        visited = AddBaseType(node, visited, "global::KeenSharp.IPoolObject<" + full + ">");
        return visited.WithMembers(visited.Members.AddRange(members.Select(m => MapTo(m, line, column))));
    }

    /// <summary>The field a pooled object keeps its pool in.</summary>
    private const string PoolHomeField = "__keenPool";

    /// <summary>The instance fields and settable auto-properties a reused object resets, in declaration order.</summary>
    private static List<ISymbol> ResettableFields(INamedTypeSymbol type)
        => [.. type.GetMembers().OfType<IFieldSymbol>()
            .Where(f => !f.IsStatic && !f.IsConst)
            .Select(f => f.AssociatedSymbol is IPropertySymbol property ? (ISymbol)property : f)];

    /// <summary><c>__KeenInit</c> and <c>__KeenNew</c> for one constructor (or the implicit one, when both are null).</summary>
    private IEnumerable<MemberDeclarationSyntax> InitAndNew(
        INamedTypeSymbol type, ConstructorDeclarationSyntax? original, ConstructorDeclarationSyntax? visited, List<ISymbol> fields, string indent, bool pooled)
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
            indent + "/// <summary><c>new " + type.Name + "(...)</c> run on an object " + (pooled ? "a pool" : "an arena") + " hands out (written by the Keen# compiler): the fields the constructor doesn't set first are reset, then its body runs.</summary>" + nl +
            indent + "private " + unsafeModifier + full + " " + InitName + "(" + string.Join(", ", parameters) + ")" + nl +
            indent + "{" + nl +
            indent + "}" + nl)!;
        yield return init.WithBody(init.Body!.WithStatements(List(statements)));

        var alloc = Allocators.AllocatorParameter;
        var allocType = Allocators.AllocatorTypeParameter;
        yield return ParseMemberDeclaration(
            nl +
            indent + "/// <summary><c>new(" + (pooled ? "pool" : "arena") + ") " + type.Name + "(...)</c> (written by the Keen# compiler): an object from <paramref name=\"" + alloc + "\"/>, then the constructor body.</summary>" + nl +
            indent + "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]" + nl +
            (pooled ? string.Empty : indent + "[" + RegionOfAllocator + "]" + nl) +
            indent + access + " static " + unsafeModifier + full + " " + NewName + "<" + allocType + ">(ref " + allocType + " " + alloc
                + string.Concat(parameters.Select(p => ", " + (pooled ? PooledParameter(p) : NewParameter(p)))) + ")" + nl +
            indent + "    where " + allocType + " : struct, " + (pooled ? Allocators.InstancePoolInterface + "<" + full + ">" : Allocators.ArenaInterface) + nl +
            indent + "    => " + alloc + (pooled ? ".NewObject()." : ".NewObject<" + full + ">().")
                + (_arenaChecks && !pooled ? StampName + "(" + alloc + ".Generation)." : string.Empty)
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

    /// <summary>An instance field of an arena or pooled class loses <c>readonly</c>: <c>__KeenInit</c> sets it on a reused object.</summary>
    private bool IsReusedClassField(IFieldSymbol field)
        => !field.IsStatic && !field.IsConst && (_facts.IsArenaClass(field.ContainingType) || _facts.IsPooledClass(field.ContainingType));

    /// <summary>
    /// A constructor parameter for a pooled class's <c>__KeenNew</c>: a pooled object lives on the heap, so a parameter
    /// its constructor keeps escapes (no <c>[StoredIn]</c>, which would name a receiver the static method doesn't have).
    /// </summary>
    private static string PooledParameter(string parameter)
        => parameter.Replace("[global::Patina.StoredIn] ", string.Empty, System.StringComparison.Ordinal)
            .Replace("[global::Patina.StoredIn]", string.Empty, System.StringComparison.Ordinal);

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
    /// At the outermost loop of a function: finds the arenas that start a loop body inside it (<see cref="IsHoistable"/>),
    /// and decides where each goes: before the outermost enclosing loop its initializer doesn't depend on.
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

    /// <summary>
    /// An arena local that a loop body starts with (<c>var arena = new Arena();</c>), of a type with a public
    /// <c>Reset()</c>, that the body uses only to allocate from (<c>new(arena)</c>), call methods on (other than
    /// <c>Dispose</c>) and pass by <c>ref</c> or <c>in</c>. Then one arena before the loop, reset at the end of every
    /// iteration, behaves the same as a new arena per iteration, and is hoisted. Anything else (a <c>move</c>, an
    /// assignment, a copy, a lambda capturing it) keeps it where it is.
    /// </summary>
    private bool IsHoistable(LocalDeclarationStatementSyntax declaration)
    {
        if (!declaration.UsingKeyword.IsKind(SyntaxKind.None)
            || declaration.Declaration.Variables is not [{ Initializer: not null } variable]
            || _model.GetDeclaredSymbol(variable) is not ILocalSymbol local
            || Allocators.KindOf(local.Type) != AllocatorKind.Arena
            || !local.Type.GetMembers("Reset").OfType<IMethodSymbol>().Any(m => !m.IsStatic && m.Parameters.Length == 0 && m.DeclaredAccessibility == Accessibility.Public)
            || declaration.Parent is not BlockSyntax body)
        {
            return false;
        }

        foreach (var reference in body.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (reference.Identifier.ValueText != variable.Identifier.ValueText
                || !SymbolEqualityComparer.Default.Equals(_model.GetSymbolInfo(reference).Symbol, local))
            {
                continue;
            }

            if (reference.Ancestors().Any(a => a is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
            {
                return false;
            }

            var allowed = reference.Parent switch
            {
                MemberAccessExpressionSyntax access when access.Expression == reference
                    => access.Name.Identifier.ValueText != "Dispose",
                ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.RefKeyword or (int)SyntaxKind.InKeyword } => true,
                ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax marker } argument
                    => OwnershipFacts.MarkerName(marker) is "NewIn" or "NewObjectIn" && marker.ArgumentList.Arguments[0] == argument,
                _ => false,
            };
            if (!allowed)
            {
                return false;
            }
        }

        return true;
    }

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
            var local = (LocalDeclarationStatementSyntax)ParseStatement(indent + "__TYPE " + name + " = __INIT;" + nl);
            local = local.ReplaceNodes(
                [Placeholder(local, "__TYPE"), Placeholder(local, "__INIT")],
                (original, _) => original.Identifier.ValueText == "__INIT" ? initializer : ((TypeSyntax)Visit(declaration.Declaration.Type)!).WithoutTrivia().WithLeadingTrivia(Whitespace(indent)).WithTrailingTrivia(Space));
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
