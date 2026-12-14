using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace KeenSharp.Compiler;

/// <summary>
/// Turns Keen# forms into C# that Roslyn can parse and bind, working on Roslyn's tokens so string literals, comments
/// and disabled code are never touched:
/// <list type="bullet">
///   <item><c>move x</c> becomes <c>global::__KeenMarkers.Move(x)</c>, and <c>take this.f</c> becomes
///   <c>global::__KeenMarkers.Take(this.f)</c>. The lowering pass replaces both markers.</item>
///   <item><c>gc { ... }</c> becomes its statements between <c>global::KeenSharp.Gc.Begin();</c> and
///   <c>global::KeenSharp.Gc.End();</c>. The braces go away, so declarations inside stay visible after the block. As an
///   embedded statement (<c>if (c) gc { ... }</c>) the braces stay.</item>
/// </list>
/// Every edit stays on its line, so the desugared text has the same line numbers as the <c>.keen</c> source.
/// </summary>
/// <remarks>
/// <c>move</c>, <c>take</c> and <c>gc</c> are contextual: <c>move</c> or <c>take</c> is a keyword only when an identifier
/// or <c>this</c> follows it, and <c>gc</c> only when <c>{</c> follows it. Elsewhere they are ordinary identifiers.
/// </remarks>
public static class Desugarer
{
    /// <summary>The marker class the desugared text calls; the binder sees it in a separate syntax tree.</summary>
    public const string MarkerTypeName = "__KeenMarkers";

    /// <summary>The marker class's source, added to the binding compilation only.</summary>
    public const string MarkerSource = """
        // Keen# markers: 'move x' and 'take this.f' desugar to these calls, which the lowering replaces.
        internal static class __KeenMarkers
        {
            public static T Move<T>(T value) => value;
            public static T Take<T>(T value) => value;
        }
        """;

    /// <summary>What <c>gc {</c> becomes.</summary>
    public const string GcBegin = "global::KeenSharp.Gc.Begin();";

    /// <summary>What the <c>}</c> closing a <c>gc</c> block becomes.</summary>
    public const string GcEnd = "global::KeenSharp.Gc.End();";

    private const string MovePrefix = "global::" + MarkerTypeName + ".Move(";
    private const string TakePrefix = "global::" + MarkerTypeName + ".Take(";

    /// <summary>Desugars one <c>.keen</c> file.</summary>
    /// <param name="text">The <c>.keen</c> source.</param>
    /// <param name="path">The file's path, used in diagnostics.</param>
    /// <param name="options">Parse options: language version and preprocessor symbols.</param>
    public static DesugarResult Desugar(string text, string path = "", CSharpParseOptions? options = null)
    {
        var source = SourceText.From(text);
        var tokens = SyntaxFactory.ParseTokens(text, options: options)
            .Where(t => !t.IsKind(SyntaxKind.EndOfFileToken))
            .ToArray();
        var braces = MatchBraces(tokens);
        var edits = new List<TextEdit>();
        var diagnostics = new List<Diagnostic>();

        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (!token.IsKind(SyntaxKind.IdentifierToken) || IsMemberName(tokens, i))
            {
                continue;
            }

            var next = i + 1 < tokens.Length ? tokens[i + 1] : default;
            switch (token.Text)
            {
                case "move" or "take":
                    DesugarMove(tokens, i, edits, diagnostics, source, path);
                    break;
                case "gc" when next.IsKind(SyntaxKind.OpenBraceToken) && !Previous(tokens, i).IsKind(SyntaxKind.NewKeyword):
                    var close = braces[i + 1];
                    if (close < 0)
                    {
                        diagnostics.Add(Error(KeenDiagnostics.KEEN001_Syntax, source, path, token.Span,
                            "This 'gc' block has no closing '}'."));
                        break;
                    }

                    if (IsEmbeddedStatementPosition(Previous(tokens, i)))
                    {
                        edits.Add(new TextEdit(token.Span, string.Empty));
                        edits.Add(new TextEdit(next.Span, "{ " + GcBegin));
                        edits.Add(new TextEdit(tokens[close].Span, GcEnd + " }"));
                    }
                    else
                    {
                        edits.Add(new TextEdit(token.Span, GcBegin));
                        edits.Add(new TextEdit(next.Span, string.Empty));
                        edits.Add(new TextEdit(tokens[close].Span, GcEnd));
                    }

                    break;
            }
        }

        edits.Sort((a, b) => a.Span.Start.CompareTo(b.Span.Start));
        var builder = new StringBuilder(text.Length + (edits.Count * 32));
        var position = 0;
        foreach (var edit in edits)
        {
            builder.Append(text, position, edit.Span.Start - position);
            builder.Append(edit.NewText);
            position = edit.Span.End;
        }

        builder.Append(text, position, text.Length - position);
        return new DesugarResult(path, source, builder.ToString(), edits, diagnostics);
    }

    private static void DesugarMove(SyntaxToken[] tokens, int i, List<TextEdit> edits, List<Diagnostic> diagnostics, SourceText source, string path)
    {
        var keyword = tokens[i];
        var next = i + 1 < tokens.Length ? tokens[i + 1] : default;
        if (next.IsKind(SyntaxKind.IdentifierToken) || next.IsKind(SyntaxKind.ThisKeyword))
        {
            // The operand: a variable, or a chain of member names (this.f, a.b.c).
            var last = i + 1;
            while (last + 2 < tokens.Length && tokens[last + 1].IsKind(SyntaxKind.DotToken) && tokens[last + 2].IsKind(SyntaxKind.IdentifierToken))
            {
                last += 2;
            }

            var after = last + 1 < tokens.Length ? tokens[last + 1] : default;
            if (after.IsKind(SyntaxKind.OpenParenToken) || after.IsKind(SyntaxKind.OpenBracketToken))
            {
                var what = after.IsKind(SyntaxKind.OpenParenToken) ? "a call" : "an element access";
                diagnostics.Add(Error(KeenDiagnostics.KEEN001_Syntax, source, path, TextSpan.FromBounds(keyword.SpanStart, after.Span.End),
                    $"'{keyword.Text}' needs a variable or a field, not {what}. The result of a call is a temporary and moves without 'move'."));
                return;
            }

            if (next.IsKind(SyntaxKind.ThisKeyword) && last == i + 1)
            {
                diagnostics.Add(Error(KeenDiagnostics.KEEN001_Syntax, source, path, TextSpan.FromBounds(keyword.SpanStart, next.Span.End),
                    $"'{keyword.Text} this' is not supported yet: consuming methods ('move this' in a declaration) come in milestone 2, phase 2."));
                return;
            }

            // 'move x' -> 'Move(x)': drop the space after the keyword too, unless a line break is in it.
            var between = TextSpan.FromBounds(keyword.SpanStart, next.SpanStart);
            var replaced = source.ToString(between).Contains('\n') ? keyword.Span : between;
            edits.Add(new TextEdit(replaced, keyword.Text == "move" ? MovePrefix : TakePrefix));
            edits.Add(new TextEdit(new TextSpan(tokens[last].Span.End, 0), ")"));
            return;
        }

        if (next.IsKind(SyntaxKind.NewKeyword) || SyntaxFacts.IsLiteralExpression(next.Kind()) || IsLiteralToken(next))
        {
            diagnostics.Add(Error(KeenDiagnostics.KEEN001_Syntax, source, path, TextSpan.FromBounds(keyword.SpanStart, next.Span.End),
                $"'{keyword.Text}' needs a variable or a field. A temporary has no other owner and moves without '{keyword.Text}'."));
        }
    }

    private static bool IsLiteralToken(SyntaxToken token)
        => token.Kind() is SyntaxKind.NumericLiteralToken or SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken
            or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.InterpolatedStringToken or SyntaxKind.SingleLineRawStringLiteralToken
            or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.NullKeyword or SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword;

    /// <summary>Whether the identifier at <paramref name="i"/> is a member name (<c>x.move</c>, <c>a::gc</c>, <c>p->take</c>).</summary>
    private static bool IsMemberName(SyntaxToken[] tokens, int i)
        => Previous(tokens, i).Kind() is SyntaxKind.DotToken or SyntaxKind.ColonColonToken or SyntaxKind.MinusGreaterThanToken;

    private static SyntaxToken Previous(SyntaxToken[] tokens, int i) => i > 0 ? tokens[i - 1] : default;

    /// <summary>
    /// Whether a statement starting after <paramref name="previous"/> is an embedded statement (the body of an
    /// <c>if</c>, <c>else</c>, loop or <c>using</c>) rather than one in a statement list.
    /// </summary>
    private static bool IsEmbeddedStatementPosition(SyntaxToken previous)
        => previous.Kind() is SyntaxKind.CloseParenToken or SyntaxKind.ElseKeyword or SyntaxKind.DoKeyword;

    /// <summary>For each brace token, the index of its partner, or -1 when it has none.</summary>
    private static int[] MatchBraces(SyntaxToken[] tokens)
    {
        var partners = new int[tokens.Length];
        var open = new Stack<int>();
        for (var i = 0; i < tokens.Length; i++)
        {
            partners[i] = -1;
            if (tokens[i].IsKind(SyntaxKind.OpenBraceToken))
            {
                open.Push(i);
            }
            else if (tokens[i].IsKind(SyntaxKind.CloseBraceToken) && open.Count > 0)
            {
                var partner = open.Pop();
                partners[partner] = i;
                partners[i] = partner;
            }
        }

        return partners;
    }

    private static Diagnostic Error(DiagnosticDescriptor descriptor, SourceText source, string path, TextSpan span, string message)
        => Diagnostic.Create(descriptor, Location.Create(path, span, source.Lines.GetLinePositionSpan(span)), message);
}

/// <summary>A replacement of <see cref="Span"/> in the original text by <see cref="NewText"/>.</summary>
public readonly record struct TextEdit(TextSpan Span, string NewText);

/// <summary>The desugared text of one <c>.keen</c> file, and the way back to the original positions.</summary>
public sealed class DesugarResult
{
    private readonly IReadOnlyList<TextEdit> _edits;

    internal DesugarResult(string path, SourceText original, string text, IReadOnlyList<TextEdit> edits, IReadOnlyList<Diagnostic> diagnostics)
    {
        Path = path;
        Original = original;
        Text = text;
        _edits = edits;
        Diagnostics = diagnostics;
    }

    /// <summary>The <c>.keen</c> file's path.</summary>
    public string Path { get; }

    /// <summary>The <c>.keen</c> source.</summary>
    public SourceText Original { get; }

    /// <summary>The desugared C#: the same lines as the source, with Keen# forms replaced.</summary>
    public string Text { get; }

    /// <summary>KEEN001 errors found while desugaring.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>The position in the <c>.keen</c> source that a position in <see cref="Text"/> came from.</summary>
    public int ToOriginal(int position)
    {
        var delta = 0;
        foreach (var edit in _edits)
        {
            var start = edit.Span.Start + delta;
            if (position < start)
            {
                break;
            }

            if (position < start + edit.NewText.Length)
            {
                return edit.Span.Start;
            }

            delta += edit.NewText.Length - edit.Span.Length;
        }

        return Math.Clamp(position - delta, 0, Original.Length);
    }

    /// <summary>The <c>.keen</c> location of a span of <see cref="Text"/>.</summary>
    public Location ToOriginalLocation(TextSpan span)
    {
        var start = ToOriginal(span.Start);
        var end = Math.Max(start, ToOriginal(span.End));
        var original = TextSpan.FromBounds(start, end);
        return Location.Create(Path, original, Original.Lines.GetLinePositionSpan(original));
    }
}
