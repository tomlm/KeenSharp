using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace KeenSharp.Compiler;

/// <summary>
/// Lowers one desugared <c>.ks</c> syntax tree to plain C#, driven by the semantic model of the binding compilation.
/// See docs/milestone2.md for the rules; in short:
/// <list type="number">
///   <item><c>move x</c> becomes <c>global::Patina.Own.Move(ref x)</c>, Patina's clearing move, and <c>take this.f</c>
///   (or <c>move this.f</c>) becomes <c>global::Patina.Own.Take(ref this.f)</c>.</item>
///   <item><c>return x;</c> of an owned local becomes <c>return global::Patina.Own.Take(ref x);</c>.</item>
///   <item>An owned local's remaining scope is wrapped in <c>try { ... } finally { x?.Dispose(); }</c>; by-value owned
///   parameters get <c>[Owns]</c> and are dropped the same way at the end of the method.</item>
///   <item>Assigning to an owned field becomes <c>global::KeenSharp.Drop.Replace(ref f, value)</c>.</item>
///   <item>A <c>.ks</c> class, or a <c>.ks</c> struct holding an owned field, gets <c>[Owned]</c>, <c>IDisposable</c>,
///   <c>[Owns]</c> on its owned fields and a <c>Dispose</c> that drops them in reverse declaration order, then its
///   allocators.</item>
///   <item>Phase 2 (Lowerer.Phase2.cs): owned arrays (rule 6), allocators (rule 7), <c>new T[n]</c> (rule 8) and
///   consuming methods (rule 10, <c>[ConsumesThis]</c>, and <c>[ReturnsThis]</c> inferred).</item>
/// </list>
/// Every token copied from the source carries its <c>.ks</c> line and column (<see cref="LineAnnotationKind"/>), so
/// <see cref="LineDirectiveWriter"/> can emit <c>#line</c> directives.
/// </summary>
internal sealed partial class Lowerer : CSharpSyntaxRewriter
{
    /// <summary>Annotation on tokens: "line,column" in the <c>.ks</c> file (1-based line, 0-based column).</summary>
    public const string LineAnnotationKind = "keen.line";

    /// <summary>Annotation on synthesized tokens that must start a line (the <c>try</c> and <c>finally</c> scaffolding).</summary>
    public const string StartsLineKind = "keen.startsline";

    private static readonly SyntaxAnnotation StartsLine = new(StartsLineKind);

    private readonly SemanticModel _model;
    private readonly SyntaxTree _tree;
    private readonly OwnershipFacts _facts;
    private readonly DesugarResult _source;
    private readonly List<Diagnostic> _diagnostics;
    private readonly string _newLine;

    /// <summary>Write the debug generation check on arena objects (<see cref="KeenCompileOptions.ArenaChecks"/>).</summary>
    private readonly bool _arenaChecks;

    /// <summary>Owned locals and parameters whose drop this lowering wrote.</summary>
    private readonly HashSet<ISymbol> _managed = new(SymbolEqualityComparer.Default);

    public Lowerer(SemanticModel model, OwnershipFacts facts, DesugarResult source, List<Diagnostic> diagnostics, bool arenaChecks = false)
    {
        _arenaChecks = arenaChecks;
        _model = model;
        _tree = model.SyntaxTree;
        _facts = facts;
        _source = source;
        _diagnostics = diagnostics;
        _newLine = source.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Source positions
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxToken VisitToken(SyntaxToken token)
    {
        var visited = base.VisitToken(token);
        if (token.RawKind == 0 || token.SyntaxTree != _tree || token.Span.IsEmpty && token.IsMissing)
        {
            return visited;
        }

        var (line, column) = Position(token.SpanStart);
        return visited.WithAdditionalAnnotations(LineAnnotation(line, column));
    }

    private static SyntaxAnnotation LineAnnotation(int line, int column) => new(LineAnnotationKind, $"{line},{column}");

    /// <summary>The <c>.ks</c> line (1-based) and column (0-based) of a position in the desugared text.</summary>
    private (int Line, int Column) Position(int desugaredPosition)
    {
        var position = _source.Original.Lines.GetLinePosition(_source.ToOriginal(desugaredPosition));
        return (position.Line + 1, position.Character);
    }

    /// <summary>Gives every token of <paramref name="node"/> that has no source position the position of <paramref name="like"/>.</summary>
    private T MapLike<T>(T node, SyntaxNodeOrToken like)
        where T : SyntaxNode
    {
        var (line, column) = Position(like.SpanStart);
        return MapTo(node, line, column);
    }

    private static T MapTo<T>(T node, int line, int column)
        where T : SyntaxNode
        => node.ReplaceTokens(
            node.DescendantTokens().Where(t => !t.HasAnnotations(LineAnnotationKind)),
            (_, t) => t.WithAdditionalAnnotations(LineAnnotation(line, column)));

    /// <summary>Where the drops for a scope go: the scope's closing token, and the indentation for the try block.</summary>
    private readonly record struct DropSite(int Line, int Column, string Indent);

    private DropSite SiteOf(SyntaxToken closing, string extraIndent)
    {
        var (line, column) = Position(closing.SpanStart);
        return new DropSite(line, column, IndentOf(closing) + extraIndent);
    }

    private string IndentOf(SyntaxToken token)
    {
        var text = _tree.GetText();
        var line = text.Lines.GetLineFromPosition(token.SpanStart);
        var start = line.Start;
        var end = start;
        while (end < line.End && char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        return text.ToString(new Microsoft.CodeAnalysis.Text.TextSpan(start, end - start));
    }

    private void Report(DiagnosticDescriptor descriptor, SyntaxNode node, string message)
        => _diagnostics.Add(Diagnostic.Create(descriptor, _source.ToOriginalLocation(node.Span), message));

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 1: move and take
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
    {
        var marker = MarkerName(node);
        if (marker is null)
        {
            return AddCallerAllocator(node, LowerConsumingCall(node) ?? (ExpressionSyntax)base.VisitInvocationExpression(node)!);
        }

        if (marker == "NewIn")
        {
            return LowerNewIn(node);
        }

        if (marker == "NewObjectIn")
        {
            return LowerNewObjectIn(node);
        }

        var keyword = marker == "Take" ? "take" : "move";
        var operand = node.ArgumentList.Arguments[0].Expression;
        var visitedOperand = ((ExpressionSyntax)Visit(operand)!).WithoutTrivia();
        var target = _model.GetSymbolInfo(operand).Symbol;
        ExpressionSyntax lowered;
        switch (target)
        {
            case IFieldSymbol field:
                lowered = OwnCall("Take", ClearableField(visitedOperand, field));
                break;
            case var _ when operand is ElementAccessExpressionSyntax element && _model.GetTypeInfo(element.Expression).Type is IArrayTypeSymbol:
                // An array element: 'take lines[i]' leaves the element empty.
                lowered = OwnCall("Take", visitedOperand);
                break;
            case IMethodSymbol { ReturnsByRef: true } or IPropertySymbol { ReturnsByRef: true }:
                // A ref-returning call or property: 'take LineAt(i)' empties the location it returns.
                lowered = OwnCall("Take", visitedOperand);
                break;
            case IMethodSymbol when operand is InvocationExpressionSyntax:
                Report(KeenDiagnostics.KEEN001_Syntax, node,
                    $"'{keyword}' needs a variable or a field, not a call. The result of a call is a temporary and moves without '{keyword}'.");
                lowered = visitedOperand;
                break;
            case ILocalSymbol or IParameterSymbol when keyword == "take":
                Report(KeenDiagnostics.KEEN002_TakeNotField, node,
                    $"'take' moves a value out of a field, but '{operand}' is a {(target is ILocalSymbol ? "local" : "parameter")}. Write 'move {operand}'.");
                lowered = visitedOperand;
                break;
            case ILocalSymbol or IParameterSymbol:
                lowered = IsOwnedVariable(target) ? OwnCall("Move", visitedOperand) : visitedOperand;
                break;
            case null when keyword == "take":
                Report(KeenDiagnostics.KEEN002_TakeNotField, node, $"'take' needs a field; '{operand}' is not one.");
                lowered = visitedOperand;
                break;
            default:
                Report(KeenDiagnostics.KEEN001_Syntax, node,
                    $"'{keyword}' needs a local, a parameter or a field; '{operand}' is {Describe(target)}.");
                lowered = visitedOperand;
                break;
        }

        return MapLike(lowered, node).WithTriviaFrom(node);
    }

    /// <summary>Whether <paramref name="symbol"/> (a local or parameter) holds an owned value.</summary>
    private bool IsOwnedVariable(ISymbol? symbol) => symbol switch
    {
        ILocalSymbol local => _managed.Contains(local) || _facts.IsOwned(local.Type),
        IParameterSymbol parameter => _managed.Contains(parameter) || _facts.IsOwned(parameter.Type) || _facts.IsOwnedArray(parameter),
        _ => false,
    };

    private static string Describe(ISymbol? symbol) => symbol switch
    {
        null => "not a variable",
        IPropertySymbol => "a property",
        IMethodSymbol => "a method",
        IEventSymbol => "an event",
        ITypeSymbol => "a type",
        _ => "a " + symbol.Kind.ToString().ToLowerInvariant(),
    };

    /// <summary>"Move", "Take", "NewIn" or "NewObjectIn" for a desugared marker call, null for any other invocation.</summary>
    private static string? MarkerName(InvocationExpressionSyntax node) => OwnershipFacts.MarkerName(node);

    private ExpressionSyntax OwnCall(string method, ExpressionSyntax location)
        => InvocationExpression(
            ParseExpression("global::Patina.Own." + method),
            ArgumentList(SingletonSeparatedList(Argument(null, Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space), location))));

    /// <summary>
    /// A field <c>Own.Take</c> clears: <c>f!</c> when it is a non-nullable reference, since <c>Take(ref T? location)</c>
    /// writes <c>null</c> to it (CS8601 otherwise). An owned field is empty once taken, which Patina tracks.
    /// </summary>
    private ExpressionSyntax ClearableField(ExpressionSyntax location, IFieldSymbol field)
        => NeedsClearSuppression(field)
            ? PostfixUnaryExpression(SyntaxKind.SuppressNullableWarningExpression, location)
            : location;

    /// <summary>Whether <paramref name="field"/> lowers to a non-nullable reference (an owned array lowers to a struct).</summary>
    private bool NeedsClearSuppression(IFieldSymbol field)
        => !field.Type.IsValueType && field.Type.NullableAnnotation != NullableAnnotation.Annotated && !_facts.IsOwnedArray(field.OriginalDefinition);

    /// <summary>The managed owned local or parameter <paramref name="expression"/> names, in its own function.</summary>
    private ISymbol? ManagedVariable(ExpressionSyntax expression)
    {
        while (expression is ParenthesizedExpressionSyntax parenthesized)
        {
            expression = parenthesized.Expression;
        }

        if (expression is not IdentifierNameSyntax identifier
            || _model.GetSymbolInfo(identifier).Symbol is not { } symbol
            || !_managed.Contains(symbol))
        {
            return null;
        }

        var function = _model.GetEnclosingSymbol(identifier.SpanStart);
        return SymbolEqualityComparer.Default.Equals(function, symbol.ContainingSymbol) ? symbol : null;
    }

    public override SyntaxNode? VisitArgument(ArgumentSyntax node)
    {
        if (!(node.Parent?.Parent is InvocationExpressionSyntax call && MarkerName(call) is not null))
        {
            CheckArgument(node);
        }

        return base.VisitArgument(node);
    }

    private void CheckArgument(ArgumentSyntax node)
    {
        if (!node.RefKindKeyword.IsKind(SyntaxKind.None) || _model.GetOperation(node) is not IArgumentOperation { Parameter: { } parameter })
        {
            return;
        }

        var expression = node.Expression;
        if (ManagedVariable(expression) is { } variable && _facts.TakesOwnership(parameter))
        {
            Report(KeenDiagnostics.KEEN006_MissingMove, expression,
                $"'{variable.Name}' is owned, and '{parameter.Name}' takes ownership. Write 'move {variable.Name}' to hand it over.");
        }
        else if (expression is InvocationExpressionSyntax inner && MarkerName(inner) == "Move"
            && IsOwnedVariable(_model.GetSymbolInfo(inner.ArgumentList.Arguments[0].Expression).Symbol)
            && _facts.OnlyBorrows(parameter))
        {
            Report(KeenDiagnostics.KEEN007_MoveIntoBorrow, expression,
                $"'{parameter.Name}' only borrows its argument, so nothing would own the moved value. Pass '{inner.ArgumentList.Arguments[0].Expression}' without 'move', or mark the parameter [Owns].");
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 2: implicit moves on return
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitReturnStatement(ReturnStatementSyntax node)
    {
        var visited = (ReturnStatementSyntax)base.VisitReturnStatement(node)!;
        return node.Expression is null || visited.Expression is null
            ? visited
            : visited.WithExpression(LowerReturnValue(node.Expression, visited.Expression));
    }

    private ExpressionSyntax LowerReturnValue(ExpressionSyntax original, ExpressionSyntax visited)
    {
        if (ManagedVariable(original) is not { } variable)
        {
            return visited;
        }

        return MapLike(OwnCall("Take", IdentifierName(Escape(variable.Name))), original).WithTriviaFrom(visited);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 3: owned locals and parameters drop at scope end
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitBlock(BlockSyntax node)
    {
        var statements = LowerStatements(node.Statements, 0, SiteOf(node.CloseBraceToken, "    "));
        return node
            .WithAttributeLists(VisitList(node.AttributeLists))
            .WithOpenBraceToken(VisitToken(node.OpenBraceToken))
            .WithStatements(List(statements))
            .WithCloseBraceToken(VisitToken(node.CloseBraceToken));
    }

    public override SyntaxNode? VisitSwitchSection(SwitchSectionSyntax node)
    {
        var last = node.Statements.LastOrDefault()?.GetLastToken() ?? node.Labels.Last().GetLastToken();
        var statements = LowerStatements(node.Statements, 0, SiteOf(last, string.Empty));
        return node.WithLabels(VisitList(node.Labels)).WithStatements(List(statements));
    }

    public override SyntaxNode? VisitCompilationUnit(CompilationUnitSyntax node)
    {
        var globals = node.Members.OfType<GlobalStatementSyntax>().ToList();
        if (globals.Count == 0)
        {
            return base.VisitCompilationUnit(node);
        }

        var lowered = LowerStatements(globals.Select(g => g.Statement).ToList(), 0, SiteOf(globals[^1].GetLastToken(), string.Empty));
        var members = new List<MemberDeclarationSyntax>();
        var emitted = false;
        foreach (var member in node.Members)
        {
            if (member is GlobalStatementSyntax)
            {
                if (!emitted)
                {
                    members.AddRange(lowered.Select(GlobalStatement));
                    emitted = true;
                }

                continue;
            }

            members.Add((MemberDeclarationSyntax)Visit(member)!);
        }

        return node
            .WithExterns(VisitList(node.Externs))
            .WithUsings(VisitList(node.Usings))
            .WithAttributeLists(VisitList(node.AttributeLists))
            .WithMembers(List(members))
            .WithEndOfFileToken(VisitToken(node.EndOfFileToken));
    }

    /// <summary>
    /// Lowers <paramref name="statements"/> from <paramref name="start"/> on. At the first declaration of an owned
    /// local, the rest of the list moves into a try block whose finally drops the local.
    /// </summary>
    private List<StatementSyntax> LowerStatements(IReadOnlyList<StatementSyntax> statements, int start, DropSite site)
    {
        if (start == 0)
        {
            CheckBlockAllocators(statements);
            if (LowerHoistedBody(statements, site) is { } hoisted)
            {
                return hoisted;
            }
        }

        var output = new List<StatementSyntax>();
        for (var i = start; i < statements.Count; i++)
        {
            if (statements[i] is LocalDeclarationStatementSyntax declaration && RegisterOwnedLocals(declaration) is { Count: > 0 } owned)
            {
                var rest = LowerStatements(statements, i + 1, site);
                output.AddRange(LowerOwnedDeclaration(declaration, owned, rest, site));
                return output;
            }

            output.Add((StatementSyntax)Visit(statements[i])!);
        }

        return output;
    }

    /// <summary>The owned locals a declaration introduces (by declarator index), now managed by this lowering.</summary>
    private Dictionary<int, ILocalSymbol> RegisterOwnedLocals(LocalDeclarationStatementSyntax declaration)
    {
        var owned = new Dictionary<int, ILocalSymbol>();
        if (declaration.IsConst || declaration.Declaration.Type is RefTypeSyntax)
        {
            return owned;
        }

        var allocator = IsAllocatorDeclaration(declaration);
        if (!declaration.UsingKeyword.IsKind(SyntaxKind.None) && !allocator)
        {
            // A C# using declaration: C# disposes it. On a value Keen# would drop anyway, the 'using' is redundant.
            if (declaration.Declaration.Variables.Any(IsOwnedLocal))
            {
                _diagnostics.Add(Diagnostic.Create(KeenDiagnostics.KEEN008_RedundantUsing, _source.ToOriginalLocation(declaration.UsingKeyword.Span),
                    $"'using' is redundant: Keen# drops '{declaration.Declaration.Variables[0].Identifier.ValueText}' at the end of its scope anyway."));
            }

            return owned;
        }

        for (var i = 0; i < declaration.Declaration.Variables.Count; i++)
        {
            if (_model.GetDeclaredSymbol(declaration.Declaration.Variables[i]) is ILocalSymbol local && (allocator || IsOwnedLocal(declaration.Declaration.Variables[i])))
            {
                owned[i] = local;
                _managed.Add(local);
            }
        }

        return owned;
    }

    /// <summary>
    /// Whether the local <paramref name="declarator"/> declares is owned: an owned type, an owned array, or a disposable
    /// value the code creates (<c>var s = new FileStream(...)</c>, <c>var o = MemoryPool&lt;byte&gt;.Shared.Rent()</c>).
    /// </summary>
    private bool IsOwnedLocal(VariableDeclaratorSyntax declarator)
    {
        if (_model.GetDeclaredSymbol(declarator) is not ILocalSymbol local)
        {
            return false;
        }

        return _facts.IsOwned(local.Type)
            || _facts.IsOwnedArrayLocal(declarator, _model)
            || (_facts.IsDisposableValueType(local.Type) && declarator.Initializer is { } initializer && OwnershipFacts.IsCreation(initializer.Value));
    }

    private List<StatementSyntax> LowerOwnedDeclaration(
        LocalDeclarationStatementSyntax declaration, Dictionary<int, ILocalSymbol> owned, List<StatementSyntax> rest, DropSite site)
    {
        var variables = declaration.Declaration.Variables;
        var type = (TypeSyntax)Visit(declaration.Declaration.Type)!;
        var statementIndent = IndentOf(declaration.GetFirstToken());
        var stripUsing = !declaration.UsingKeyword.IsKind(SyntaxKind.None);   // an allocator: the compiler drops it

        // One statement per declarator, so each owned local is dropped even when a later initializer throws.
        var pieces = new List<LocalDeclarationStatementSyntax>();
        for (var i = 0; i < variables.Count; i++)
        {
            var variable = (VariableDeclaratorSyntax)Visit(variables[i])!;
            if (owned.ContainsKey(i) && variable.Initializer is null)
            {
                // The finally reads the local, so it must be definitely assigned: start it empty.
                variable = MapLike(variable.WithInitializer(EqualsValueClause(
                    Token(SyntaxKind.EqualsToken).WithLeadingTrivia(Space).WithTrailingTrivia(Space),
                    PostfixUnaryExpression(SyntaxKind.SuppressNullableWarningExpression, LiteralExpression(SyntaxKind.DefaultLiteralExpression)))), variables[i]);
            }

            var last = i == variables.Count - 1;
            var semicolon = last
                ? VisitToken(declaration.SemicolonToken)
                : MapLike(ParseStatement(";" + _newLine), variables[i]).GetFirstToken();
            var pieceType = owned.TryGetValue(i, out var pieceLocal) && declaration.Declaration.Type is ArrayTypeSyntax && _facts.IsOwnedArrayLocal(variables[i], _model)
                ? LowerDeclaredType(pieceLocal.Type, type)
                : type;
            LocalDeclarationStatementSyntax piece;
            if (i == 0)
            {
                piece = ((LocalDeclarationStatementSyntax)VisitLocalDeclarationStatementHeader(declaration))
                    .WithDeclaration(VariableDeclaration(pieceType, SingletonSeparatedList(variable)))
                    .WithSemicolonToken(semicolon);
                if (stripUsing)
                {
                    var usingTrivia = piece.UsingKeyword.LeadingTrivia;
                    piece = piece.WithUsingKeyword(default).WithAwaitKeyword(default);
                    piece = piece.ReplaceToken(piece.GetFirstToken(), piece.GetFirstToken().WithLeadingTrivia(usingTrivia));
                }
            }
            else
            {
                piece = LocalDeclarationStatement(VariableDeclaration(
                        pieceType.WithLeadingTrivia(Whitespace(statementIndent)),
                        SingletonSeparatedList(variable.WithLeadingTrivia(Space))))
                    .WithSemicolonToken(semicolon);
                piece = MapLike(piece, variables[i]);
            }

            pieces.Add(piece);
        }

        IReadOnlyList<StatementSyntax> body = rest;
        for (var i = pieces.Count - 1; i >= 0; i--)
        {
            body = owned.TryGetValue(i, out var local)
                ? [pieces[i], TryFinally(body, [local], site)]
                : [pieces[i], .. body];
        }

        return [.. body];
    }

    /// <summary>The declaration's modifiers and attributes, visited, with its first token's trivia.</summary>
    private SyntaxNode VisitLocalDeclarationStatementHeader(LocalDeclarationStatementSyntax declaration)
        => declaration
            .WithAttributeLists(VisitList(declaration.AttributeLists))
            .WithAwaitKeyword(VisitToken(declaration.AwaitKeyword))
            .WithUsingKeyword(VisitToken(declaration.UsingKeyword))
            .WithModifiers(VisitList(declaration.Modifiers));

    /// <summary>
    /// <c>try { body } finally { drops }</c>. A drop after a move (<c>Own.Move(ref x)</c>) finds the variable empty, and
    /// Patina knows it: dropping a moved-and-cleared variable is quiet, and releases it on the paths where it wasn't moved.
    /// </summary>
    private TryStatementSyntax TryFinally(IReadOnlyList<StatementSyntax> body, IReadOnlyList<ISymbol> dropOrder, DropSite site)
        => TryFinally(body, [.. dropOrder.Select(DropText)], site);

    private TryStatementSyntax TryFinally(IReadOnlyList<StatementSyntax> body, IReadOnlyList<string> dropTexts, DropSite site)
    {
        var nl = _newLine;
        var indent = site.Indent;
        var drops = string.Concat(dropTexts.Select(d => indent + "    " + d + nl));
        var text =
            indent + "try" + nl +
            indent + "{" + nl +
            indent + "}" + nl +
            indent + "finally" + nl +
            indent + "{" + nl +
            drops +
            indent + "}" + nl;
        var statement = (TryStatementSyntax)ParseStatement(text);
        statement = statement.ReplaceTokens(
            [statement.TryKeyword, statement.Block.OpenBraceToken, statement.Block.CloseBraceToken, statement.Finally!.FinallyKeyword,
                statement.Finally.Block.OpenBraceToken, statement.Finally.Block.CloseBraceToken],
            (_, t) => t.WithAdditionalAnnotations(StartsLine));
        var finallyBlock = statement.Finally!.Block;
        finallyBlock = finallyBlock.WithStatements(List(finallyBlock.Statements.Select(s => MapTo(s, site.Line, site.Column))));
        return statement
            .WithBlock(statement.Block.WithStatements(List(body)))
            .WithFinally(statement.Finally.WithBlock(finallyBlock));
    }

    private static string DropText(ISymbol symbol)
    {
        var type = symbol switch
        {
            ILocalSymbol local => local.Type,
            IParameterSymbol parameter => parameter.Type,
            IFieldSymbol field => field.Type,
            _ => throw new ArgumentException("Not a variable: " + symbol, nameof(symbol)),
        };
        var name = symbol is IFieldSymbol ? "this." + Escape(symbol.Name) : Escape(symbol.Name);
        return name + (OwnershipFacts.IsNullable(type) ? "?" : string.Empty) + ".Dispose();";
    }

    private static string Escape(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None
            ? "@" + name
            : name;

    // Owned parameters: [Owns], and dropped when the method returns.

    public override SyntaxNode? VisitMethodDeclaration(MethodDeclarationSyntax node)
    {
        var symbol = _model.GetDeclaredSymbol(node);
        var owned = RegisterOwnedParameters(node.ParameterList);
        var visited = (MethodDeclarationSyntax)base.VisitMethodDeclaration(node)!;

        if (symbol is not null && _facts.IsOwnedArray(symbol))
        {
            visited = visited.WithReturnType(LowerDeclaredType(symbol.ReturnType, visited.ReturnType));
        }

        if (owned.Count > 0)
        {
            visited = visited.WithParameterList(AddOwns(visited.ParameterList, owned));
            var body = WrapBody(node.Body, node.ExpressionBody, node.SemicolonToken, visited.Body, visited.ExpressionBody, owned, symbol);
            visited = body is null ? visited : visited.WithBody(body).WithExpressionBody(null).WithSemicolonToken(default);
        }

        if (symbol is null)
        {
            return visited;
        }

        visited = visited.WithParameterList(AddRegionFacts(node.ParameterList, visited.ParameterList));

        if (OwnershipFacts.IsConsuming(symbol) && _facts.IsKeenOwnedType(symbol.ContainingType) && !MovesThis(node))
        {
            visited = LowerConsumingMethod(node, visited, symbol);
        }
        else if (InfersReturnsThis(node, symbol))
        {
            visited = AddAttribute(visited, "global::Patina.ReturnsThis");
        }

        if (Allocators.UsesAllocator(symbol))
        {
            visited = LowerUsesAllocatorMethod(node, visited, symbol);
        }

        return visited;
    }

    public override SyntaxNode? VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
    {
        var owned = RegisterOwnedParameters(node.ParameterList);
        var visited = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node)!;
        visited = visited.WithParameterList(AddRegionFacts(node.ParameterList, visited.ParameterList));
        if (owned.Count == 0)
        {
            return visited;
        }

        visited = visited.WithParameterList(AddOwns(visited.ParameterList, owned));
        var body = WrapBody(node.Body, node.ExpressionBody, node.SemicolonToken, visited.Body, visited.ExpressionBody, owned, _model.GetDeclaredSymbol(node));
        return body is null ? visited : visited.WithBody(body).WithExpressionBody(null).WithSemicolonToken(default);
    }

    public override SyntaxNode? VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
    {
        var owned = RegisterOwnedParameters(node.ParameterList);
        var visited = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node)!;
        if (_model.GetDeclaredSymbol(node) is IMethodSymbol function && _facts.IsOwnedArray(function))
        {
            visited = visited.WithReturnType(LowerDeclaredType(function.ReturnType, visited.ReturnType));
        }

        if (owned.Count > 0)
        {
            visited = visited.WithParameterList(AddOwns(visited.ParameterList, owned));
            var body = WrapBody(node.Body, node.ExpressionBody, node.SemicolonToken, visited.Body, visited.ExpressionBody, owned, _model.GetDeclaredSymbol(node) as IMethodSymbol);
            visited = body is null ? visited : visited.WithBody(body).WithExpressionBody(null).WithSemicolonToken(default);
        }

        return _model.GetDeclaredSymbol(node) is IMethodSymbol symbol && Allocators.UsesAllocator(symbol)
            ? LowerUsesAllocatorFunction(node, visited, symbol)
            : visited;
    }

    private List<(int Index, IParameterSymbol Symbol)> RegisterOwnedParameters(ParameterListSyntax list)
    {
        var owned = new List<(int, IParameterSymbol)>();
        for (var i = 0; i < list.Parameters.Count; i++)
        {
            if (_model.GetDeclaredSymbol(list.Parameters[i]) is { } parameter && _facts.IsOwnedKeenParameter(parameter))
            {
                owned.Add((i, parameter));
                _managed.Add(parameter);
            }
        }

        return owned;
    }

    private ParameterListSyntax AddOwns(ParameterListSyntax list, List<(int Index, IParameterSymbol Symbol)> owned)
    {
        var parameters = list.Parameters;
        foreach (var (index, symbol) in owned)
        {
            if (symbol.GetAttributes().Any(a => a.AttributeClass?.Name == "OwnsAttribute"))
            {
                continue;
            }

            parameters = parameters.Replace(parameters[index], AddAttribute(parameters[index], "global::Patina.Owns"));
        }

        return list.WithParameters(parameters);
    }

    /// <summary>
    /// Patina's <c>[Borrowed]</c> or <c>[StoredIn]</c> on each parameter Keen# inferred one for (arena classes and
    /// delegates; <see cref="RegionInference"/>), so Patina checks arena objects passed to it (PAT032), and C# callers see
    /// the same contract.
    /// </summary>
    private ParameterListSyntax AddRegionFacts(ParameterListSyntax original, ParameterListSyntax visited)
    {
        var parameters = visited.Parameters;
        for (var i = 0; i < original.Parameters.Count && i < parameters.Count; i++)
        {
            if (_model.GetDeclaredSymbol(original.Parameters[i]) is not { } symbol || _facts.Regions.FactFor(symbol) is not { } fact)
            {
                continue;
            }

            var attribute = fact.Kind switch
            {
                ParameterRegion.Borrowed => "global::Patina.Borrowed",
                ParameterRegion.StoredIn => fact.Target is null ? "global::Patina.StoredIn" : "global::Patina.StoredIn(\"" + fact.Target + "\")",
                _ => null,
            };
            if (attribute is not null)
            {
                parameters = parameters.Replace(parameters[i], AddAttribute(parameters[i], attribute));
            }
        }

        return visited.WithParameters(parameters);
    }

    /// <summary>
    /// Puts <c>[name]</c> first on the node's line, taking over its leading trivia. <paramref name="name"/> may carry
    /// arguments (<c>N.A("x")</c>) and a <c>return: </c> target.
    /// </summary>
    private T AddAttribute<T>(T node, string name)
        where T : SyntaxNode
    {
        var first = node.GetFirstToken();
        AttributeTargetSpecifierSyntax? target = null;
        if (name.StartsWith("return: ", StringComparison.Ordinal))
        {
            target = AttributeTargetSpecifier(Token(SyntaxKind.ReturnKeyword)).WithTrailingTrivia(Space);
            name = name["return: ".Length..];
        }

        var open = name.IndexOf('(');
        var attributeSyntax = open < 0
            ? Attribute(ParseName(name))
            : Attribute(ParseName(name[..open]), ParseAttributeArgumentList(name[open..]));
        var attribute = AttributeList(target, SingletonSeparatedList(attributeSyntax))
            .WithLeadingTrivia(first.LeadingTrivia)
            .WithTrailingTrivia(Space);
        var (line, column) = AnnotatedPosition(first) ?? Position(first.SpanStart);
        attribute = MapTo(attribute, line, column);
        var bare = node.ReplaceToken(first, first.WithLeadingTrivia());
        return bare switch
        {
            ParameterSyntax p => (T)(SyntaxNode)p.WithAttributeLists(p.AttributeLists.Insert(0, attribute)),
            MemberDeclarationSyntax m => (T)(SyntaxNode)m.WithAttributeLists(m.AttributeLists.Insert(0, attribute)),
            _ => throw new ArgumentException("Cannot add an attribute to " + node.Kind(), nameof(node)),
        };
    }

    /// <summary>The <c>.ks</c> position a token carries, if any.</summary>
    internal static (int Line, int Column)? AnnotatedPosition(SyntaxToken token)
    {
        var data = token.GetAnnotations(LineAnnotationKind).FirstOrDefault()?.Data;
        if (data is null)
        {
            return null;
        }

        var comma = data.IndexOf(',');
        return (int.Parse(data.AsSpan(0, comma)), int.Parse(data.AsSpan(comma + 1)));
    }

    /// <summary>
    /// The method's body wrapped in <c>try { ... } finally { drop parameters }</c>, an expression body becoming a block;
    /// null when there is no body (abstract, partial, extern).
    /// </summary>
    private BlockSyntax? WrapBody(
        BlockSyntax? originalBody, ArrowExpressionClauseSyntax? originalArrow, SyntaxToken originalSemicolon,
        BlockSyntax? body, ArrowExpressionClauseSyntax? arrow, List<(int Index, IParameterSymbol Symbol)> owned, IMethodSymbol? method)
        => WrapBody(originalBody, originalArrow, originalSemicolon, body, arrow, [.. owned.Select(o => (ISymbol)o.Symbol).Reverse().Select(DropText)], method, []);

    /// <summary>
    /// The method's body wrapped in <c>try { ... } finally { drops }</c>, an expression body becoming a block, with
    /// <paramref name="prefix"/> before the try; null when there is no body (abstract, partial, extern). The original
    /// body (or arrow) gives the drop site: its closing brace.
    /// </summary>
    private BlockSyntax? WrapBody(
        BlockSyntax? originalBody, ArrowExpressionClauseSyntax? originalArrow, SyntaxToken originalSemicolon,
        BlockSyntax? body, ArrowExpressionClauseSyntax? arrow, IReadOnlyList<string> drops, IMethodSymbol? method, IReadOnlyList<StatementSyntax> prefix)
    {
        if (body is not null && (originalBody is not null || originalArrow is not null))
        {
            var bodySite = originalBody is not null
                ? SiteOf(originalBody.CloseBraceToken, "    ")
                : SiteOf(originalArrow!.ArrowToken, "    ");   // an expression body that an earlier wrap made a block
            var statements = body.Statements.ToList();

            return body.WithStatements(List<StatementSyntax>([.. prefix.Select(p => p.WithLeadingTrivia(Whitespace(bodySite.Indent)).WithTrailingTrivia(EndOfLine(_newLine))), TryFinally(statements, drops, bodySite)]));
        }

        if (originalArrow is null || arrow is null)
        {
            return null;
        }

        // 'M(Frame f) => expr;' becomes '{ try { return expr; } finally { drop f } }', all mapped to the arrow's line.
        var (line, column) = Position(originalArrow.ArrowToken.SpanStart);
        var indent = IndentOf(originalArrow.ArrowToken);
        var site = new DropSite(line, column, indent + "    ");
        StatementSyntax statement = IsVoidLike(method)
            ? ExpressionStatement(arrow.Expression.WithoutTrivia())
            : ReturnStatement(LowerReturnValue(originalArrow.Expression, arrow.Expression).WithoutTrivia().WithLeadingTrivia(Space));
        statement = MapTo(statement.WithLeadingTrivia(Whitespace(indent + "        ")).WithTrailingTrivia(EndOfLine(_newLine)), line, column);
        return Block(
            MapTo(Token(SyntaxKind.OpenBraceToken), line, column)
                .WithLeadingTrivia(EndOfLine(_newLine), Whitespace(indent))
                .WithTrailingTrivia(EndOfLine(_newLine)),
            List<StatementSyntax>([.. prefix.Select(p => p.WithLeadingTrivia(Whitespace(indent + "    ")).WithTrailingTrivia(EndOfLine(_newLine))), TryFinally([statement], drops, site)]),
            MapTo(Token(SyntaxKind.CloseBraceToken), line, column)
                .WithLeadingTrivia(Whitespace(indent))
                .WithTrailingTrivia(originalSemicolon.TrailingTrivia));
    }

    private static SyntaxToken MapTo(SyntaxToken token, int line, int column)
        => token.WithAdditionalAnnotations(LineAnnotation(line, column));

    private static bool IsVoidLike(IMethodSymbol? method)
        => method is null
            || method.ReturnsVoid
            || method.MethodKind == MethodKind.Constructor
            || (method.IsAsync && method.ReturnType is INamedTypeSymbol { IsGenericType: false, Name: "Task" or "ValueTask" });

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 4: overwriting an owned field drops the old value
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitAssignmentExpression(AssignmentExpressionSyntax node)
    {
        if (!node.IsKind(SyntaxKind.SimpleAssignmentExpression)
            || !IsStatementPosition(node)
            || OwnedLocationName(node.Left) is not { } locationName)
        {
            return base.VisitAssignmentExpression(node);
        }

        if (ManagedVariable(node.Right) is { } variable)
        {
            Report(KeenDiagnostics.KEEN006_MissingMove, node.Right,
                $"'{variable.Name}' is owned. Write 'move {variable.Name}' to store it in '{locationName}'.");
        }

        var left = ((ExpressionSyntax)Visit(node.Left)!).WithoutTrivia();
        var right = ((ExpressionSyntax)Visit(node.Right)!).WithoutTrivia();
        var call = InvocationExpression(
            ParseExpression("global::KeenSharp.Drop.Replace"),
            ArgumentList(SeparatedList(
                [Argument(null, Token(SyntaxKind.RefKeyword).WithTrailingTrivia(Space), left), Argument(right)],
                [Token(SyntaxKind.CommaToken).WithTrailingTrivia(Space)])));
        return MapLike(call, node).WithTriviaFrom(node);
    }

    /// <summary>
    /// Whether the assignment's value is unused, so it can become a call that returns nothing: an expression statement,
    /// or the expression body of a member or lambda that returns nothing.
    /// </summary>
    private bool IsStatementPosition(AssignmentExpressionSyntax node)
        => node.Parent switch
        {
            ExpressionStatementSyntax => true,
            ArrowExpressionClauseSyntax arrow => _model.GetEnclosingSymbol(arrow.SpanStart) is IMethodSymbol method && IsVoidLike(method),
            LambdaExpressionSyntax lambda => _model.GetSymbolInfo(lambda).Symbol is IMethodSymbol { ReturnsVoid: true },
            _ => false,
        };

    /// <summary>
    /// The name of the owned location <paramref name="left"/> assigns to, or null when it isn't one: an owned field, an
    /// element of an owned array of owned values, or the location a ref-returning call of an owned type returns.
    /// </summary>
    private string? OwnedLocationName(ExpressionSyntax left)
    {
        var symbol = _model.GetSymbolInfo(left).Symbol;
        switch (left)
        {
            case ElementAccessExpressionSyntax element
                when _model.GetTypeInfo(element.Expression).Type is IArrayTypeSymbol { Rank: 1 } array
                    && _facts.IsOwnedOrArray(array.ElementType)
                    && _facts.IsOwnedArrayLocation(element.Expression, _model):
                return element.ToString();
            case InvocationExpressionSyntax when symbol is IMethodSymbol { ReturnsByRef: true } method
                && (_facts.IsOwned(method.ReturnType) || _facts.IsOwnedArray(method.OriginalDefinition)):
                return left.ToString();
        }

        return symbol is IFieldSymbol field && _facts.IsOwnedField(field.OriginalDefinition) && (!field.IsReadOnly || StripsReadOnly(field.OriginalDefinition))
            ? field.Name
            : null;
    }

    /// <summary>Owned instance fields of an owned <c>.ks</c> type lose <c>readonly</c>: dropping or taking them writes them.</summary>
    private bool StripsReadOnly(IFieldSymbol field)
        => !field.IsStatic && !field.IsConst && _facts.IsOwnedField(field) && _facts.IsKeenOwnedType(field.ContainingType);

    // ---------------------------------------------------------------------------------------------------------------
    // Rule 5: owned classes
    // ---------------------------------------------------------------------------------------------------------------

    public override SyntaxNode? VisitFieldDeclaration(FieldDeclarationSyntax node)
    {
        var visited = (FieldDeclarationSyntax)base.VisitFieldDeclaration(node)!;
        if (node.Declaration.Variables.Count == 0
            || _model.GetDeclaredSymbol(node.Declaration.Variables[0]) is not IFieldSymbol field)
        {
            return visited;
        }

        if (_facts.IsOwnedArray(field))
        {
            visited = visited.WithDeclaration(visited.Declaration.WithType(LowerDeclaredType(field.Type, visited.Declaration.Type)));
        }

        if (OwnershipFacts.IsAllocatorField(field))
        {
            visited = RemoveAllocatorAttribute(visited);
        }

        // A static allocator (design.md's AppPools.Buffers) lives for the whole app: the field owns it, and nothing
        // drops it. [Owns] tells Patina so; 'new(AppPools.Buffers) T[n]' then allocates from it.
        if (field.IsStatic && Allocators.IsAllocatorType(field.Type)
            && !field.GetAttributes().Any(a => a.AttributeClass?.Name == "OwnsAttribute"))
        {
            return AddAttribute(visited, "global::Patina.Owns");
        }

        var arenaField = IsArenaClassField(field);
        if (!StripsReadOnly(field) && !arenaField)
        {
            return visited;
        }

        var readOnly = visited.Modifiers.IndexOf(SyntaxKind.ReadOnlyKeyword);
        if (readOnly >= 0)
        {
            var token = visited.Modifiers[readOnly];
            var modifiers = visited.Modifiers.RemoveAt(readOnly);
            visited = visited.WithModifiers(modifiers);
            if (readOnly == 0 && visited.AttributeLists.Count == 0)
            {
                var first = visited.GetFirstToken();
                visited = visited.ReplaceToken(first, first.WithLeadingTrivia(token.LeadingTrivia));
            }
        }

        return arenaField || field.GetAttributes().Any(a => a.AttributeClass?.Name == "OwnsAttribute")
            ? visited
            : AddAttribute(visited, "global::Patina.Owns");
    }

    public override SyntaxNode? VisitClassDeclaration(ClassDeclarationSyntax node)
    {
        var visited = (ClassDeclarationSyntax)base.VisitClassDeclaration(node)!;
        if (_model.GetDeclaredSymbol(node) is { } symbol && _facts.IsNativeClass(symbol))
        {
            return LowerNativeClass(node, visited, symbol);
        }

        return AddUnsafe(node, LowerArenaClass(node, LowerOwnedType(node, visited)));
    }

    public override SyntaxNode? VisitStructDeclaration(StructDeclarationSyntax node)
        => AddUnsafe(node, LowerOwnedType(node, (TypeDeclarationSyntax)base.VisitStructDeclaration(node)!));

    public override SyntaxNode? VisitRecordDeclaration(RecordDeclarationSyntax node)
        => AddUnsafe(node, (TypeDeclarationSyntax)base.VisitRecordDeclaration(node)!);

    /// <summary>Rule 5 for an owned <c>.ks</c> class or struct: <c>[Owned]</c>, <c>IDisposable</c> and the compiler-written <c>Dispose</c>.</summary>
    private TypeDeclarationSyntax LowerOwnedType(TypeDeclarationSyntax node, TypeDeclarationSyntax visited)
    {
        var symbol = _model.GetDeclaredSymbol(node);
        if (symbol is null || !_facts.IsKeenOwnedType(symbol) || symbol.DeclaringSyntaxReferences[0].GetSyntax() != node)
        {
            return visited;
        }

        CheckTypeAllocators(symbol);
        visited = AddOrExtendDispose(node, visited, symbol);
        if (!symbol.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_IDisposable))
        {
            visited = AddDisposableBase(node, visited);
        }

        if (!symbol.GetAttributes().Any(a => a.AttributeClass?.Name == "OwnedAttribute"))
        {
            visited = AddAttribute(visited, "global::Patina.Owned");
        }

        return visited;
    }

    private TypeDeclarationSyntax AddDisposableBase(TypeDeclarationSyntax original, TypeDeclarationSyntax visited)
    {
        var (line, column) = Position(original.Identifier.SpanStart);
        var disposable = MapTo(SimpleBaseType(ParseTypeName("global::System.IDisposable")), line, column);
        if (visited.BaseList is { } baseList)
        {
            var last = baseList.Types.Last();
            var types = baseList.Types
                .Replace(last, last.WithTrailingTrivia())
                .Add(disposable.WithLeadingTrivia(Space).WithTrailingTrivia(last.GetTrailingTrivia()));
            return visited.WithBaseList(baseList.WithTypes(types));
        }

        var header = visited.ParameterList?.CloseParenToken ?? visited.TypeParameterList?.GreaterThanToken ?? visited.Identifier;
        var trailing = header.TrailingTrivia;
        var updated = visited.ReplaceToken(header, header.WithTrailingTrivia(Space));
        var colon = MapTo(Token(SyntaxKind.ColonToken).WithTrailingTrivia(Space), line, column);
        return updated.WithBaseList(BaseList(colon, SingletonSeparatedList<BaseTypeSyntax>(disposable.WithTrailingTrivia(trailing))));
    }

    /// <summary>
    /// The compiler-written <c>Dispose</c>: owned fields dropped in reverse declaration order, then the base class's
    /// <c>Dispose</c> when it is an owned <c>.ks</c> class too. A hand-written <c>Dispose()</c> runs first, like
    /// Rust's <c>Drop</c>: its body is wrapped in <c>try { ... } finally { drop fields }</c>.
    /// </summary>
    private TypeDeclarationSyntax AddOrExtendDispose(TypeDeclarationSyntax original, TypeDeclarationSyntax visited, INamedTypeSymbol symbol)
    {
        // Owned fields in reverse declaration order, then allocators in reverse declaration order: an allocator goes
        // after everything allocated from it.
        var owned = symbol.GetMembers().OfType<IFieldSymbol>()
            .Where(f => !f.IsStatic && !f.IsConst && !f.IsImplicitlyDeclared && _facts.IsOwnedField(f))
            .ToList();
        var fields = owned.Where(f => !OwnershipFacts.IsAllocatorField(f)).Reverse()
            .Concat(owned.Where(OwnershipFacts.IsAllocatorField).Reverse())
            .ToList();
        var ownedBase = symbol.BaseType is { } baseType && _facts.IsKeenClass(baseType);
        var (line, column) = Position(original.Identifier.SpanStart);
        var memberIndent = IndentOf(original.CloseBraceToken) + "    ";
        var nl = _newLine;
        var drops = fields.Select(f => "global::Patina.Own.Take(ref this." + Escape(f.Name) + (NeedsClearSuppression(f) ? "!" : string.Empty) + ")" + (OwnershipFacts.IsNullable(f.Type) ? "?" : string.Empty) + ".Dispose();").ToList();

        var handWritten = original.Members.OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.ValueText == "Dispose" && m.ParameterList.Parameters.Count == 0 && m.Arity == 0
                && !m.Modifiers.Any(SyntaxKind.StaticKeyword));
        if (handWritten is not null)
        {
            if (drops.Count == 0)
            {
                return visited;
            }

            var index = original.Members.IndexOf(handWritten);
            var method = (MethodDeclarationSyntax)visited.Members[index];
            var bodyIndent = memberIndent + "    ";
            var finallyText = "finally" + nl + bodyIndent + "{" + nl + string.Concat(drops.Select(d => bodyIndent + "    " + d + nl)) + bodyIndent + "}" + nl;
            var at = handWritten.Body is { } b ? Position(b.CloseBraceToken.SpanStart) : Position(handWritten.SpanStart);
            var finallyClause = MapTo(((TryStatementSyntax)ParseStatement("try { } " + finallyText)).Finally!, at.Line, at.Column)
                .WithLeadingTrivia(Whitespace(bodyIndent));
            BlockSyntax userBody;
            if (method.Body is { } body)
            {
                userBody = body;
            }
            else
            {
                var expression = method.ExpressionBody!.Expression;
                userBody = MapTo(Block(ExpressionStatement(expression.WithoutTrivia()).WithLeadingTrivia(Whitespace(bodyIndent + "    ")).WithTrailingTrivia(EndOfLine(nl))), at.Line, at.Column);
            }

            var tryStatement = MapTo(TryStatement(
                    Token(SyntaxKind.TryKeyword).WithLeadingTrivia(Whitespace(bodyIndent)).WithTrailingTrivia(EndOfLine(nl)),
                    userBody.WithOpenBraceToken(userBody.OpenBraceToken.WithLeadingTrivia(Whitespace(bodyIndent)))
                        .WithCloseBraceToken(userBody.CloseBraceToken.WithLeadingTrivia(Whitespace(bodyIndent)).WithTrailingTrivia(EndOfLine(nl))),
                    default,
                    finallyClause), at.Line, at.Column);
            var wrapped = MapTo(Block(SingletonList<StatementSyntax>(tryStatement)), at.Line, at.Column);
            wrapped = wrapped
                .WithOpenBraceToken(wrapped.OpenBraceToken.WithLeadingTrivia(Whitespace(memberIndent)).WithTrailingTrivia(EndOfLine(nl)))
                .WithCloseBraceToken(wrapped.CloseBraceToken.WithLeadingTrivia(Whitespace(memberIndent)).WithTrailingTrivia(EndOfLine(nl)));
            var updated = method.WithBody(wrapped).WithExpressionBody(null).WithSemicolonToken(default);
            updated = updated.WithParameterList(updated.ParameterList.WithTrailingTrivia(EndOfLine(nl)));
            return visited.WithMembers(visited.Members.Replace(method, updated));
        }

        var modifier = ownedBase ? "override " : symbol.IsSealed || symbol.TypeKind == TypeKind.Struct ? string.Empty : "virtual ";
        var summary = fields.Any(OwnershipFacts.IsAllocatorField)
            ? "Drops the owned fields, then the allocators, each in reverse declaration order (written by the Keen# compiler)."
            : "Drops the owned fields, in reverse declaration order (written by the Keen# compiler).";
        var text =
            memberIndent + "/// <summary>" + summary + "</summary>" + nl +
            memberIndent + "public " + modifier + "void Dispose()" + nl +
            memberIndent + "{" + nl +
            string.Concat(drops.Select(d => memberIndent + "    " + d + nl)) +
            (ownedBase ? memberIndent + "    base.Dispose();" + nl : string.Empty) +
            memberIndent + "}" + nl;
        var dispose = MapTo((MethodDeclarationSyntax)ParseMemberDeclaration(text)!, line, column);
        return visited.WithMembers(visited.Members.Add(dispose));
    }
}
