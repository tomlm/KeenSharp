using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace KeenSharp.Compiler;

/// <summary>
/// Phase 3, the native backing (docs/milestone2.md): an owned class allocated from a <c>NativeArena</c> (a native class,
/// <see cref="OwnershipFacts.IsNativeClass"/>) becomes design.md's "struct handle over native memory".
/// <list type="bullet">
///   <item><c>class C</c> becomes <c>unsafe struct C</c>. Its constructors become <c>__KeenInit</c> instance methods,
///   and <c>__KeenNew(ref arena, args)</c> takes a zeroed struct from the arena
///   (<c>KeenSharp.Native.Allocator.NewObject&lt;C, TArena&gt;</c>, through <c>IArena.New&lt;C&gt;()</c>) and runs the
///   constructor body on it.</item>
///   <item>A reference to <c>C</c> becomes a <c>C*</c> handle: every type written <c>C</c> or <c>C?</c> in <c>.ks</c> code,
///   member access on a handle (<c>p.M()</c> becomes <c>p-&gt;M()</c>), <c>p is null</c> (<c>p == null</c>), <c>p!</c>
///   (<c>p</c>), and <c>this</c> used as a value inside <c>C</c> (a pointer to the struct).</item>
///   <item>Every type declared in a <c>.ks</c> file is <c>unsafe</c> once the compilation has a native class.</item>
/// </list>
/// </summary>
internal sealed partial class Lowerer
{
    // ---------------------------------------------------------------------------------------------------------------
    // The class becomes a struct
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>class C { ... }</c> as <c>unsafe struct C { ... }</c>: constructors become <c>__KeenInit</c> methods, instance field
    /// initializers move into them, and <c>__KeenNew</c> allocates from a native allocator.
    /// </summary>
    private StructDeclarationSyntax LowerNativeClass(ClassDeclarationSyntax node, ClassDeclarationSyntax visited, INamedTypeSymbol symbol)
    {
        var indent = IndentOf(node.CloseBraceToken) + "    ";
        var (line, column) = Position(node.Identifier.SpanStart);

        var members = new List<MemberDeclarationSyntax>();
        var initializers = new List<(string Name, ExpressionSyntax Value)>();
        for (var i = 0; i < node.Members.Count; i++)
        {
            switch (visited.Members[i])
            {
                case ConstructorDeclarationSyntax constructor when !constructor.Modifiers.Any(SyntaxKind.StaticKeyword):
                    continue;
                case FieldDeclarationSyntax field when !field.Modifiers.Any(SyntaxKind.StaticKeyword) && !field.Modifiers.Any(SyntaxKind.ConstKeyword)
                    && field.Declaration.Variables.Any(v => v.Initializer is not null):
                    // A struct with field initializers needs a constructor: the initializers run in __KeenInit instead.
                    initializers.AddRange(field.Declaration.Variables.Where(v => v.Initializer is not null).Select(v => (Escape(v.Identifier.ValueText), v.Initializer!.Value.WithoutTrivia())));
                    members.Add(field.WithDeclaration(field.Declaration.WithVariables(SeparatedList(
                        field.Declaration.Variables.Select(v => v.Initializer is null ? v : v.WithInitializer(null).WithTrailingTrivia(v.Initializer.GetTrailingTrivia())),
                        field.Declaration.Variables.GetSeparators()))));
                    break;
                default:
                    members.Add(visited.Members[i]);
                    break;
            }
        }

        if (_arenaChecks)
        {
            // The debug check: each struct is followed by its arena's generation (Allocator.NewObjectWithGeneration).
            var full = FullName(symbol);
            var nl = _newLine;
            members.Add(MapTo(ParseMemberDeclaration(
                nl + indent + "/// <summary><paramref name=\"value\"/>, after checking that its arena hasn't been reset or disposed since it was handed out (the debug check, written by the Keen# compiler).</summary>" + nl +
                indent + "internal static " + full + "* " + LiveName + "([global::Patina.Borrowed] " + full + "* value)" + nl +
                indent + "{" + nl +
                indent + "    if (value != null)" + nl +
                indent + "    {" + nl +
                indent + "        global::KeenSharp.Native.Allocator.GenerationOf(value).ThrowIfStale(\"" + node.Identifier.ValueText + "\");" + nl +
                indent + "    }" + nl + nl +
                indent + "    return value;" + nl +
                indent + "}" + nl)!, line, column));
        }

        var constructors = node.Members.OfType<ConstructorDeclarationSyntax>().Where(c => !c.Modifiers.Any(SyntaxKind.StaticKeyword)).ToList();
        if (constructors.Count == 0)
        {
            members.AddRange(NativeInitAndNew(symbol, null, null, initializers, indent).Select(m => MapTo(m, line, column)));
        }

        foreach (var constructor in constructors)
        {
            var visitedConstructor = (ConstructorDeclarationSyntax)visited.Members[node.Members.IndexOf(constructor)];
            members.AddRange(NativeInitAndNew(symbol, constructor, visitedConstructor, initializers, indent).Select(m => MapTo(m, line, column)));
        }

        // The modifiers without the ones a struct can't have, and 'unsafe': the struct holds and hands out pointers.
        var modifiers = visited.Modifiers.Where(m => m.Kind() is not (SyntaxKind.SealedKeyword or SyntaxKind.AbstractKeyword or SyntaxKind.StaticKeyword)).ToList();
        var keyword = visited.Keyword;
        if (!modifiers.Any(m => m.IsKind(SyntaxKind.UnsafeKeyword)))
        {
            if (modifiers.Count == 0)
            {
                modifiers.Add(MapTo(Token(keyword.LeadingTrivia, SyntaxKind.UnsafeKeyword, TriviaList(Space)), line, column));
                keyword = keyword.WithLeadingTrivia();
            }
            else
            {
                modifiers.Add(MapTo(Token(SyntaxKind.UnsafeKeyword).WithTrailingTrivia(Space), line, column));
            }
        }

        var structKeyword = Token(keyword.LeadingTrivia, SyntaxKind.StructKeyword, keyword.TrailingTrivia)
            .WithAdditionalAnnotations(keyword.GetAnnotations(LineAnnotationKind));
        var lowered = StructDeclaration(
            visited.AttributeLists, TokenList(modifiers), structKeyword, visited.Identifier, visited.TypeParameterList, visited.ParameterList,
            visited.BaseList, visited.ConstraintClauses, visited.OpenBraceToken, List(members), visited.CloseBraceToken, visited.SemicolonToken);

        // Its values (C* handles) live in the region of the NativeArena they came from (Patina, PAT032).
        return AddAttribute(lowered, "global::Patina.ArenaObject");
    }

    /// <summary>
    /// <c>__KeenInit</c> (the constructor body run on a zeroed block: the field initializers, then the body) and the static
    /// <c>__KeenNew</c> that <c>new C(args)</c> from a native allocator lowers to, for one constructor or the implicit one.
    /// </summary>
    private IEnumerable<MemberDeclarationSyntax> NativeInitAndNew(
        INamedTypeSymbol type, ConstructorDeclarationSyntax? original, ConstructorDeclarationSyntax? visited, List<(string Name, ExpressionSyntax Value)> initializers, string indent)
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
        if (access.Length == 0 || access.Contains("protected", System.StringComparison.Ordinal))
        {
            access = access.Replace("protected", "private", System.StringComparison.Ordinal).Trim();   // a struct has no derived types
            access = access.Length == 0 || access == "private private" ? "private" : access;
        }

        var bodyIndent = indent + "    ";
        var statements = new List<StatementSyntax>();
        if (original?.Initializer is { } chained && chained.ThisOrBaseKeyword.IsKind(SyntaxKind.ThisKeyword))
        {
            statements.Add(ParseStatement(bodyIndent + "this." + InitName + visited!.Initializer!.ArgumentList.WithoutTrivia().ToString() + ";" + nl));
        }
        else
        {
            foreach (var (name, value) in initializers)
            {
                var assignment = (ExpressionStatementSyntax)ParseStatement(bodyIndent + "this." + name + " = __VALUE;" + nl);
                statements.Add(assignment.ReplaceNode(Placeholder(assignment, "__VALUE"), value));
            }
        }

        if (visited?.Body is { } body)
        {
            statements.AddRange(body.Statements);
        }
        else if (visited?.ExpressionBody is { } arrow)
        {
            statements.Add(ExpressionStatement(arrow.Expression.WithoutTrivia()).WithLeadingTrivia(Whitespace(bodyIndent)).WithTrailingTrivia(EndOfLine(nl)));
        }

        var init = (MethodDeclarationSyntax)ParseMemberDeclaration(
            nl +
            indent + "/// <summary><c>new " + type.Name + "(...)</c> run on a zeroed block of native memory (written by the Keen# compiler): the field initializers, then the constructor body.</summary>" + nl +
            indent + "private void " + InitName + "(" + string.Join(", ", parameters) + ")" + nl +
            indent + "{" + nl +
            indent + "}" + nl)!;
        yield return init.WithBody(init.Body!.WithStatements(List(statements)));

        yield return ParseMemberDeclaration(
            nl +
            indent + "/// <summary><c>new(arena) " + type.Name + "(...)</c> (written by the Keen# compiler): a zeroed struct from <paramref name=\"" + Allocators.AllocatorParameter + "\"/>, then the constructor body.</summary>" + nl +
            indent + "[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]" + nl +
            indent + "[" + RegionOfAllocator + "]" + nl +
            indent + access + " static " + full + "* " + NewName + "<" + Allocators.AllocatorTypeParameter + ">(ref " + Allocators.AllocatorTypeParameter + " " + Allocators.AllocatorParameter
                + string.Concat(parameters.Select(p => ", " + NewParameter(p))) + ")" + nl +
            indent + "    where " + Allocators.AllocatorTypeParameter + " : struct, " + Allocators.ArenaInterface + nl +
            indent + "{" + nl +
            indent + "    var __keenThis = global::KeenSharp.Native.Allocator." + (_arenaChecks ? "NewObjectWithGeneration" : "NewObject") + "<" + full + ", " + Allocators.AllocatorTypeParameter + ">(ref " + Allocators.AllocatorParameter + ");" + nl +
            indent + "    __keenThis->" + InitName + "(" + string.Join(", ", arguments) + ");" + nl +
            indent + "    return __keenThis;" + nl +
            indent + "}" + nl)!;
    }

    /// <summary>Adds <c>unsafe</c> to a top-level type of a <c>.ks</c> file once the compilation has a native class: its code may hold <c>C*</c> handles.</summary>
    private TypeDeclarationSyntax AddUnsafe(TypeDeclarationSyntax original, TypeDeclarationSyntax visited)
    {
        if (!_facts.HasNativeClasses
            || original.Parent is not (BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
            || visited.Modifiers.Any(SyntaxKind.UnsafeKeyword))
        {
            return visited;
        }

        var (line, column) = Position(original.Keyword.SpanStart);
        if (visited.Modifiers.Count == 0)
        {
            var keyword = visited.Keyword;
            return visited
                .WithKeyword(keyword.WithLeadingTrivia())
                .WithModifiers(TokenList(MapTo(Token(keyword.LeadingTrivia, SyntaxKind.UnsafeKeyword, TriviaList(Space)), line, column)));
        }

        return visited.WithModifiers(visited.Modifiers.Add(MapTo(Token(SyntaxKind.UnsafeKeyword).WithTrailingTrivia(Space), line, column)));
    }

    // ---------------------------------------------------------------------------------------------------------------
    // References become handles
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>Whether <paramref name="type"/> (a written type) names a native class.</summary>
    private bool NamesNativeClass(TypeSyntax type)
        => _facts.HasNativeClasses && !type.IsVar && _model.GetSymbolInfo(type).Symbol is ITypeSymbol symbol && _facts.IsNativeClass(symbol);

    /// <summary>Whether a written type at <paramref name="node"/> stands for a value of that type (not a qualifier or the type of <c>new</c>).</summary>
    private static bool IsTypeUse(TypeSyntax node)
        => SyntaxFacts.IsInTypeOnlyContext(node)
            && node.Parent is not (QualifiedNameSyntax or AliasQualifiedNameSyntax or NullableTypeSyntax or ObjectCreationExpressionSyntax
                or ExplicitInterfaceSpecifierSyntax or NameMemberCrefSyntax or QualifiedCrefSyntax or TypeCrefSyntax);

    private TypeSyntax Handle(TypeSyntax visited, SyntaxNodeOrToken mapAt)
        => PointerType(visited.WithoutTrailingTrivia(), MapLike(Token(SyntaxKind.AsteriskToken).WithTrailingTrivia(visited.GetTrailingTrivia()), mapAt));

    private SyntaxToken MapLike(SyntaxToken token, SyntaxNodeOrToken like)
    {
        var (line, column) = Position(like.SpanStart);
        return token.WithAdditionalAnnotations(LineAnnotation(line, column));
    }

    public override SyntaxNode? VisitNullableType(NullableTypeSyntax node)
    {
        if (NamesNativeClass(node.ElementType) && node.Parent is not (QualifiedNameSyntax or ObjectCreationExpressionSyntax))
        {
            var element = ((TypeSyntax)Visit(node.ElementType)!).WithTrailingTrivia(VisitToken(node.QuestionToken).TrailingTrivia);
            return Handle(element, node.QuestionToken);
        }

        return base.VisitNullableType(node);
    }

    public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
    {
        var visited = base.VisitIdentifierName(node);
        return IsTypeUse(node) && NamesNativeClass(node) ? Handle((TypeSyntax)visited!, node.Identifier) : visited;
    }

    public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax node)
    {
        var visited = base.VisitQualifiedName(node);
        return IsTypeUse(node) && NamesNativeClass(node) ? Handle((TypeSyntax)visited!, node.Right.Identifier) : visited;
    }

    public override SyntaxNode? VisitAliasQualifiedName(AliasQualifiedNameSyntax node)
    {
        var visited = base.VisitAliasQualifiedName(node);
        return IsTypeUse(node) && NamesNativeClass(node) ? Handle((TypeSyntax)visited!, node.Name.Identifier) : visited;
    }

    /// <summary>Whether <paramref name="expression"/> is a handle to a native class (not a type name, not <c>this</c> or <c>base</c>).</summary>
    private bool IsHandle(ExpressionSyntax expression)
        => _facts.HasNativeClasses
            && expression is not (ThisExpressionSyntax or BaseExpressionSyntax)
            && _model.GetTypeInfo(expression).Type is { } type
            && _facts.IsNativeClass(type)
            && _model.GetSymbolInfo(expression).Symbol is not ITypeSymbol;

    /// <summary>
    /// <c>p.M</c> on a handle becomes <c>p-&gt;M</c>. With the debug check on, a member access through a reference to an
    /// arena object (managed or native, not <c>this</c>) first checks it: <c>C.__KeenLive(p).M</c>.
    /// </summary>
    public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
    {
        if (!node.IsKind(SyntaxKind.SimpleMemberAccessExpression) || !IsHandle(node.Expression))
        {
            var visited = base.VisitMemberAccessExpression(node);
            return visited is MemberAccessExpressionSyntax access && IsCheckedReference(node.Expression, out var arenaClass)
                ? access.WithExpression(Live(arenaClass, node.Expression, access.Expression))
                : visited;
        }

        var expression = (ExpressionSyntax)Visit(node.Expression)!;
        if (IsCheckedReference(node.Expression, out var nativeClass))
        {
            expression = Live(nativeClass, node.Expression, expression);
        }

        var dot = VisitToken(node.OperatorToken);
        var arrow = Token(dot.LeadingTrivia, SyntaxKind.MinusGreaterThanToken, dot.TrailingTrivia).WithAdditionalAnnotations(dot.GetAnnotations(LineAnnotationKind));
        return MemberAccessExpression(SyntaxKind.PointerMemberAccessExpression, expression, arrow, (SimpleNameSyntax)Visit(node.Name)!);
    }

    /// <summary>
    /// With the debug check on, whether <paramref name="expression"/> is a reference to an arena object (a managed arena
    /// class or a native handle) whose member access should check it: not <c>this</c>, <c>base</c>, a type name, or
    /// inside <c>nameof</c>.
    /// </summary>
    private bool IsCheckedReference(ExpressionSyntax expression, out INamedTypeSymbol arenaClass)
    {
        arenaClass = null!;
        if (!_arenaChecks
            || expression is ThisExpressionSyntax or BaseExpressionSyntax
            || _model.GetTypeInfo(expression).Type is not INamedTypeSymbol type
            || !_facts.IsArenaClass(type)
            || _model.GetSymbolInfo(expression).Symbol is ITypeSymbol or INamespaceSymbol
            || expression.Ancestors().Any(a => a is InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } }))
        {
            return false;
        }

        arenaClass = type;
        return true;
    }

    /// <summary><c>global::N.C.__KeenLive(visited)</c>: the debug check on an arena-object reference.</summary>
    private ExpressionSyntax Live(INamedTypeSymbol arenaClass, ExpressionSyntax original, ExpressionSyntax visited)
    {
        var call = InvocationExpression(
            MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, ParseTypeName(FullName(arenaClass)), IdentifierName(LiveName)),
            ArgumentList(SingletonSeparatedList(Argument(visited.WithoutTrivia()))));

        // In an interpolation hole, 'global::' would read as a format specifier: parenthesize.
        ExpressionSyntax result = original.Ancestors().Any(a => a is InterpolationSyntax) ? ParenthesizedExpression(call) : call;
        return MapLike(result, original).WithTriviaFrom(visited);
    }

    /// <summary><c>p!</c> on a handle is just <c>p</c>: a pointer has no nullable annotation.</summary>
    public override SyntaxNode? VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax node)
        => node.IsKind(SyntaxKind.SuppressNullableWarningExpression) && IsHandle(node.Operand)
            ? ((ExpressionSyntax)Visit(node.Operand)!).WithTrailingTrivia(VisitToken(node.OperatorToken).TrailingTrivia)
            : base.VisitPostfixUnaryExpression(node);

    /// <summary><c>p is null</c> and <c>p is not null</c> on a handle become <c>p == null</c> and <c>p != null</c>.</summary>
    public override SyntaxNode? VisitIsPatternExpression(IsPatternExpressionSyntax node)
    {
        if (!IsHandle(node.Expression))
        {
            return base.VisitIsPatternExpression(node);
        }

        var (kind, pattern) = node.Pattern switch
        {
            ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } constant => (SyntaxKind.EqualsExpression, (SyntaxNode)constant),
            UnaryPatternSyntax { Pattern: ConstantPatternSyntax { Expression: LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression } } constant } => (SyntaxKind.NotEqualsExpression, constant),
            _ => (SyntaxKind.None, null),
        };
        if (pattern is null)
        {
            Report(KeenDiagnostics.KEEN001_Syntax, node,
                $"'{node.Expression}' is a handle to a native struct here: only 'is null' and 'is not null' work on it.");
            return base.VisitIsPatternExpression(node);
        }

        var isToken = VisitToken(node.IsKeyword);
        var operatorToken = Token(isToken.LeadingTrivia, kind == SyntaxKind.EqualsExpression ? SyntaxKind.EqualsEqualsToken : SyntaxKind.ExclamationEqualsToken, isToken.TrailingTrivia)
            .WithAdditionalAnnotations(isToken.GetAnnotations(LineAnnotationKind));
        var nullLiteral = (ExpressionSyntax)Visit(((ConstantPatternSyntax)pattern).Expression)!;
        return BinaryExpression(kind, (ExpressionSyntax)Visit(node.Expression)!, operatorToken, nullLiteral.WithTrailingTrivia(node.Pattern.GetTrailingTrivia()));
    }

    /// <summary>
    /// <c>this</c> used as a value inside a native class (passed, stored, returned) is a handle to the struct:
    /// <c>(C*)Unsafe.AsPointer(ref this)</c>. The struct is in native memory, which never moves.
    /// </summary>
    public override SyntaxNode? VisitThisExpression(ThisExpressionSyntax node)
    {
        var visited = base.VisitThisExpression(node);
        if (!_facts.HasNativeClasses
            || node.Parent is MemberAccessExpressionSyntax { Expression: var receiver } && receiver == node
            || node.Parent is ArgumentSyntax { RefKindKeyword.RawKind: not (int)SyntaxKind.None }
            || _model.GetTypeInfo(node).Type is not { } type
            || !_facts.IsNativeClass(type))
        {
            return visited;
        }

        var pointer = ParseExpression("((" + FullName(type) + "*)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref this))");
        return MapLike(pointer, node).WithTriviaFrom(node);
    }
}
