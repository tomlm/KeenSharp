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
///   <item>Allocator declarations. In a class or struct body, <c>using new Pool&lt;T&gt;(...);</c> becomes the field
///   <c>[global::__KeenAllocator] Pool&lt;T&gt; __keenAlloc0 = new Pool&lt;T&gt;(...);</c>, and <c>using Pool&lt;T&gt; name = ...;</c>
///   becomes <c>[global::__KeenAllocator] Pool&lt;T&gt; name = ...;</c>. In a block, <c>using new Pool&lt;T&gt;(...);</c> becomes
///   <c>using var __keenAlloc0 = new Pool&lt;T&gt;(...);</c>; the named form is already a C# using declaration.</item>
///   <item><c>new(x) T[n]</c> becomes <c>global::__KeenMarkers.NewIn(x, new T[n])</c>, and <c>new(x) C(args)</c> becomes
///   <c>global::__KeenMarkers.NewObjectIn(x, new C(args))</c>.</item>
///   <item><c>R M(...) uses allocator</c> loses <c>uses allocator</c> and gets <c>[global::__KeenUsesAllocator]</c>
///   before its modifiers: the method allocates from its caller's allocator.</item>
/// </list>
/// Every edit stays on its line, so the desugared text has the same line numbers as the <c>.ks</c> source.
/// </summary>
/// <remarks>
/// <c>move</c> and <c>take</c> are contextual: either is a keyword only when an identifier or <c>this</c> follows it.
/// Elsewhere they are ordinary identifiers. The
/// operand of <c>move</c> or <c>take</c> is a chain of names, element accesses and calls (<c>this.lines[i]</c>,
/// <c>LineAt(i)</c>); the lowering decides whether it can be moved from.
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
            public static T[] NewIn<TAllocator, T>(TAllocator allocator, T[] array) => array;
            public static T NewObjectIn<TAllocator, T>(TAllocator allocator, T value) => value;

            // 'new(heap)': the GC heap, whatever allocator is in scope.
            public static readonly HeapAllocator Heap = default;

            public readonly struct HeapAllocator
            {
            }
        }

        // A method declared 'uses allocator': it allocates from its caller's allocator.
        [global::System.AttributeUsage(global::System.AttributeTargets.Method)]
        internal sealed class __KeenUsesAllocatorAttribute : global::System.Attribute
        {
        }

        // A field declared with 'using' in a class or struct body: an allocator.
        [global::System.AttributeUsage(global::System.AttributeTargets.Field)]
        internal sealed class __KeenAllocatorAttribute : global::System.Attribute
        {
        }
        """;

    /// <summary>The attribute that marks an allocator field (without the <c>Attribute</c> suffix).</summary>
    public const string AllocatorAttributeName = "__KeenAllocator";

    /// <summary>The attribute that marks a <c>uses allocator</c> method (without the <c>Attribute</c> suffix).</summary>
    public const string UsesAllocatorAttributeName = "__KeenUsesAllocator";

    /// <summary>The prefix of the name an unnamed allocator gets.</summary>
    public const string UnnamedAllocatorPrefix = "__keenAlloc";

    private const string MovePrefix = "global::" + MarkerTypeName + ".Move(";
    private const string TakePrefix = "global::" + MarkerTypeName + ".Take(";
    private const string NewInPrefix = "global::" + MarkerTypeName + ".NewIn(";
    private const string NewObjectInPrefix = "global::" + MarkerTypeName + ".NewObjectIn(";

    /// <summary>What <c>heap</c> in <c>new(heap)</c> desugars to.</summary>
    private const string HeapMarker = "global::" + MarkerTypeName + ".Heap";

    /// <summary>The name of the marker type <see cref="HeapMarker"/> has.</summary>
    public const string HeapAllocatorTypeName = "HeapAllocator";

    /// <summary>Desugars one <c>.ks</c> file.</summary>
    /// <param name="text">The <c>.ks</c> source.</param>
    /// <param name="path">The file's path, used in diagnostics.</param>
    /// <param name="options">Parse options: language version and preprocessor symbols.</param>
    public static DesugarResult Desugar(string text, string path = "", CSharpParseOptions? options = null)
    {
        var source = SourceText.From(text);
        var tokens = SyntaxFactory.ParseTokens(text, options: options)
            .Where(t => !t.IsKind(SyntaxKind.EndOfFileToken))
            .ToArray();
        var braces = MatchBraces(tokens);
        var enclosing = EnclosingBraces(tokens);
        var edits = new List<TextEdit>();
        var diagnostics = new List<Diagnostic>();
        var allocators = 0;

        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.IsKind(SyntaxKind.UsingKeyword))
            {
                DesugarAllocator(tokens, i, enclosing[i] >= 0 && IsTypeBody(tokens, enclosing[i]), ref allocators, edits, diagnostics, source, path);
                continue;
            }

            if (token.IsKind(SyntaxKind.NewKeyword))
            {
                DesugarNewIn(tokens, braces, i, edits, source);
                continue;
            }

            if (!token.IsKind(SyntaxKind.IdentifierToken) || IsMemberName(tokens, i))
            {
                continue;
            }

            var next = i + 1 < tokens.Length ? tokens[i + 1] : default;
            if (token.Text == "uses" && next.IsKind(SyntaxKind.IdentifierToken) && next.Text == "allocator" && IsUsesAllocatorClause(tokens, braces, i))
            {
                DesugarUsesAllocator(tokens, braces, i, edits);
                i++;
                continue;
            }

            switch (token.Text)
            {
                case "move" when next.IsKind(SyntaxKind.ThisKeyword) && IsReceiverParameter(tokens, braces, i):
                    RemoveReceiverParameter(tokens, braces, i, edits, diagnostics, source, path);
                    i++;
                    break;
                case "move" or "take":
                    i = DesugarMove(tokens, braces, i, edits, diagnostics, source, path);
                    break;
            }
        }

        edits = [.. edits.OrderBy(e => e.Span.Start)];   // stable: insertions at one position keep their order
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

    /// <summary>Desugars <c>move</c>/<c>take</c> at <paramref name="i"/>; returns the index of the last token it consumed.</summary>
    private static int DesugarMove(SyntaxToken[] tokens, int[] partners, int i, List<TextEdit> edits, List<Diagnostic> diagnostics, SourceText source, string path)
    {
        var keyword = tokens[i];
        var next = i + 1 < tokens.Length ? tokens[i + 1] : default;
        if (next.IsKind(SyntaxKind.IdentifierToken) || next.IsKind(SyntaxKind.ThisKeyword))
        {
            // The operand: a variable, or a chain of member names, element accesses and calls (this.f, a[i].b, At(i)).
            var last = i + 1;
            while (last + 1 < tokens.Length)
            {
                var after = tokens[last + 1];
                if (after.IsKind(SyntaxKind.DotToken) && last + 2 < tokens.Length && tokens[last + 2].IsKind(SyntaxKind.IdentifierToken))
                {
                    last += 2;
                }
                else if ((after.IsKind(SyntaxKind.OpenBracketToken) || after.IsKind(SyntaxKind.OpenParenToken)) && partners[last + 1] > last + 1)
                {
                    last = partners[last + 1];
                }
                else
                {
                    break;
                }
            }

            if (next.IsKind(SyntaxKind.ThisKeyword) && last == i + 1)
            {
                diagnostics.Add(Error(KeenDiagnostics.KEEN001_Syntax, source, path, TextSpan.FromBounds(keyword.SpanStart, next.Span.End),
                    $"'{keyword.Text} this' isn't valid: 'this' can't be moved out of. A method that takes ownership of its receiver is marked [ConsumesThis] (Patina), as in '[ConsumesThis] public R Build()', and calling it moves the receiver."));
                return i + 1;
            }

            // 'move x' -> 'Move(x)': drop the space after the keyword too, unless a line break is in it.
            var between = TextSpan.FromBounds(keyword.SpanStart, next.SpanStart);
            var replaced = source.ToString(between).Contains('\n') ? keyword.Span : between;
            edits.Add(new TextEdit(replaced, keyword.Text == "move" ? MovePrefix : TakePrefix));
            edits.Add(new TextEdit(new TextSpan(tokens[last].Span.End, 0), ")"));

            // A move inside the operand (an index computed from a moved value) is desugared too; its edits nest.
            for (var j = i + 2; j <= last; j++)
            {
                if (tokens[j].IsKind(SyntaxKind.IdentifierToken) && tokens[j].Text is "move" or "take" && !IsMemberName(tokens, j))
                {
                    j = DesugarMove(tokens, partners, j, edits, diagnostics, source, path);
                }
            }

            return last;
        }

        if (next.IsKind(SyntaxKind.NewKeyword) || SyntaxFacts.IsLiteralExpression(next.Kind()) || IsLiteralToken(next))
        {
            diagnostics.Add(Error(KeenDiagnostics.KEEN001_Syntax, source, path, TextSpan.FromBounds(keyword.SpanStart, next.Span.End),
                $"'{keyword.Text}' needs a variable or a field. A temporary has no other owner and moves without '{keyword.Text}'."));
        }

        return i;
    }

    /// <summary>
    /// Whether <c>move this</c> at <paramref name="i"/> opens a method's parameter list: <c>M(move this)</c> or
    /// <c>M(move this, int x)</c>, where the list is followed by a body (<c>{</c>, <c>=&gt;</c> or <c>where</c>). That was
    /// an earlier draft's consuming method, now <c>[ConsumesThis]</c>.
    /// </summary>
    private static bool IsReceiverParameter(SyntaxToken[] tokens, int[] partners, int i)
    {
        if (i < 2 || !tokens[i - 1].IsKind(SyntaxKind.OpenParenToken) || i + 2 >= tokens.Length
            || !(tokens[i + 2].IsKind(SyntaxKind.CloseParenToken) || tokens[i + 2].IsKind(SyntaxKind.CommaToken)))
        {
            return false;
        }

        var close = partners[i - 1];
        if (close < 0 || close + 1 >= tokens.Length)
        {
            return false;
        }

        var name = tokens[i - 2];
        var beforeName = i >= 3 ? tokens[i - 3] : default;
        var body = tokens[close + 1];
        return (name.IsKind(SyntaxKind.IdentifierToken) || name.IsKind(SyntaxKind.GreaterThanToken))
            && !beforeName.IsKind(SyntaxKind.NewKeyword) && !beforeName.IsKind(SyntaxKind.DotToken)
            && (body.IsKind(SyntaxKind.OpenBraceToken) || body.IsKind(SyntaxKind.EqualsGreaterThanToken)
                || (body.IsKind(SyntaxKind.IdentifierToken) && body.Text == "where"));
    }

    /// <summary>
    /// <c>M(move this, int x)</c>: KEEN001, pointing at the attribute that replaced it. <c>move this</c> (and its comma)
    /// is removed, so the rest of the file still binds.
    /// </summary>
    private static void RemoveReceiverParameter(
        SyntaxToken[] tokens, int[] partners, int i, List<TextEdit> edits, List<Diagnostic> diagnostics, SourceText source, string path)
    {
        var close = partners[i - 1];
        var n = i - 2;
        for (var depth = 0; n > 0 && (depth > 0 || !tokens[n].IsKind(SyntaxKind.IdentifierToken)); n--)
        {
            depth += tokens[n].IsKind(SyntaxKind.GreaterThanToken) ? 1 : tokens[n].IsKind(SyntaxKind.LessThanToken) ? -1 : 0;
        }

        var name = tokens[n].Text;
        var rest = tokens[i + 2].IsKind(SyntaxKind.CloseParenToken) ? string.Empty : "...";
        diagnostics.Add(Error(KeenDiagnostics.KEEN001_Syntax, source, path, TextSpan.FromBounds(tokens[i].SpanStart, tokens[i + 1].Span.End),
            $"'move this' was replaced by the [ConsumesThis] attribute: write '[ConsumesThis] public R {name}({rest})' (with 'using Patina;')."));

        var end = tokens[i + 2].IsKind(SyntaxKind.CommaToken) ? tokens[i + 3].SpanStart : tokens[close].SpanStart;
        edits.Add(new TextEdit(TextSpan.FromBounds(tokens[i].SpanStart, end), string.Empty));
    }

    /// <summary>
    /// <c>new(x) T[n]</c> becomes <c>global::__KeenMarkers.NewIn(x, new T[n])</c>, and <c>new(x) C(args)</c> becomes
    /// <c>global::__KeenMarkers.NewObjectIn(x, new C(args))</c>. Target-typed <c>new(x)</c> followed by a type and
    /// <c>[</c> or <c>(</c> is never C#.
    /// </summary>
    private static void DesugarNewIn(SyntaxToken[] tokens, int[] partners, int i, List<TextEdit> edits, SourceText source)
    {
        if (i + 1 >= tokens.Length || !tokens[i + 1].IsKind(SyntaxKind.OpenParenToken) || partners[i + 1] < 0)
        {
            return;
        }

        var close = partners[i + 1];
        var typeStart = close + 1;
        if (typeStart >= tokens.Length || !(tokens[typeStart].IsKind(SyntaxKind.IdentifierToken) || SyntaxFacts.IsPredefinedType(tokens[typeStart].Kind())))
        {
            return;
        }

        // The element type: names, dots, '::', generic arguments and '?', up to the '[' of the size.
        var depth = 0;
        var j = typeStart;
        for (; j < tokens.Length; j++)
        {
            var kind = tokens[j].Kind();
            if (kind == SyntaxKind.LessThanToken)
            {
                depth++;
            }
            else if (kind == SyntaxKind.GreaterThanToken)
            {
                depth--;
            }
            else if ((kind == SyntaxKind.OpenBracketToken || kind == SyntaxKind.OpenParenToken) && depth == 0)
            {
                break;
            }
            else if (!(kind is SyntaxKind.IdentifierToken or SyntaxKind.DotToken or SyntaxKind.ColonColonToken or SyntaxKind.QuestionToken
                or SyntaxKind.CommaToken || SyntaxFacts.IsPredefinedType(kind)))
            {
                return;
            }
        }

        if (j >= tokens.Length || partners[j] < 0)
        {
            return;
        }

        // new(heap): the GC heap, overriding any allocator in scope ('heap' is contextual here).
        if (close == i + 3 && tokens[i + 2].IsKind(SyntaxKind.IdentifierToken) && tokens[i + 2].ValueText == "heap")
        {
            edits.Add(new TextEdit(tokens[i + 2].Span, HeapMarker));
        }

        var gap = TextSpan.FromBounds(tokens[close].SpanStart, tokens[typeStart].SpanStart);
        if (tokens[j].IsKind(SyntaxKind.OpenParenToken))
        {
            // new(x) C(args), and an object initializer if one follows: the whole creation goes in the marker.
            var last = partners[j];
            if (last + 1 < tokens.Length && tokens[last + 1].IsKind(SyntaxKind.OpenBraceToken) && partners[last + 1] > last)
            {
                last = partners[last + 1];
            }

            edits.Add(new TextEdit(TextSpan.FromBounds(tokens[i].SpanStart, tokens[i + 1].Span.End), NewObjectInPrefix));
            edits.Add(new TextEdit(source.ToString(gap).Contains('\n') ? tokens[close].Span : gap, ", new "));
            edits.Add(new TextEdit(new TextSpan(tokens[last].Span.End, 0), ")"));
            return;
        }

        var end = partners[j];
        while (end + 2 < tokens.Length && tokens[end + 1].IsKind(SyntaxKind.OpenBracketToken) && partners[end + 1] > end)
        {
            end = partners[end + 1];   // jagged: new(x) T[n][]
        }

        edits.Add(new TextEdit(TextSpan.FromBounds(tokens[i].SpanStart, tokens[i + 1].Span.End), NewInPrefix));
        edits.Add(new TextEdit(source.ToString(gap).Contains('\n') ? tokens[close].Span : gap, ", new "));
        edits.Add(new TextEdit(new TextSpan(tokens[end].Span.End, 0), ")"));
    }

    /// <summary>
    /// Allocator declarations. In a type body <c>using</c> is never C#: <c>using new A(...);</c> becomes a field
    /// <c>[global::__KeenAllocator] A __keenAllocN = new A(...);</c>, and <c>using A name ...;</c> becomes
    /// <c>[global::__KeenAllocator] A name ...;</c>. In a block, <c>using new A(...);</c> becomes
    /// <c>using var __keenAllocN = new A(...);</c>; everything else there is a C# <c>using</c> and stays.
    /// </summary>
    private static void DesugarAllocator(
        SyntaxToken[] tokens, int i, bool inTypeBody, ref int counter, List<TextEdit> edits, List<Diagnostic> diagnostics, SourceText source, string path)
    {
        var next = i + 1 < tokens.Length ? tokens[i + 1] : default;
        if (next.IsKind(SyntaxKind.NewKeyword))
        {
            var name = UnnamedAllocatorPrefix + counter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!inTypeBody)
            {
                counter++;
                edits.Add(new TextEdit(tokens[i].Span, "using var " + name + " ="));
                return;
            }

            // The type: the tokens between 'new' and the '(' of the arguments.
            var depth = 0;
            var open = -1;
            for (var j = i + 2; j < tokens.Length && !tokens[j].IsKind(SyntaxKind.SemicolonToken); j++)
            {
                if (tokens[j].IsKind(SyntaxKind.LessThanToken))
                {
                    depth++;
                }
                else if (tokens[j].IsKind(SyntaxKind.GreaterThanToken))
                {
                    depth--;
                }
                else if (tokens[j].IsKind(SyntaxKind.OpenParenToken) && depth == 0)
                {
                    open = j;
                    break;
                }
            }

            if (open <= i + 2)
            {
                diagnostics.Add(Error(KeenDiagnostics.KEEN001_Syntax, source, path, TextSpan.FromBounds(tokens[i].SpanStart, next.Span.End),
                    "An allocator declaration is 'using new Allocator(...);' or 'using Allocator name = new(...);'."));
                return;
            }

            counter++;
            var type = source.ToString(TextSpan.FromBounds(tokens[i + 2].SpanStart, tokens[open - 1].Span.End));
            edits.Add(new TextEdit(tokens[i].Span, "[global::" + AllocatorAttributeName + "] " + type + " " + name + " ="));
            return;
        }

        if (inTypeBody)
        {
            edits.Add(new TextEdit(tokens[i].Span, "[global::" + AllocatorAttributeName + "]"));
        }
    }

    /// <summary>
    /// Whether <c>uses</c> at <paramref name="i"/> (followed by <c>allocator</c>) ends a method's or local function's
    /// header: it follows the parameter list's <c>)</c>, whose <c>(</c> follows the name (or its type parameters), and
    /// comes before the body (<c>{</c>, <c>=&gt;</c>), a constraint (<c>where</c>) or <c>;</c>.
    /// </summary>
    private static bool IsUsesAllocatorClause(SyntaxToken[] tokens, int[] partners, int i)
    {
        if (i < 3 || i + 2 >= tokens.Length || !tokens[i - 1].IsKind(SyntaxKind.CloseParenToken) || partners[i - 1] < 1)
        {
            return false;
        }

        var after = tokens[i + 2];
        if (!(after.Kind() is SyntaxKind.OpenBraceToken or SyntaxKind.EqualsGreaterThanToken or SyntaxKind.SemicolonToken
            || (after.IsKind(SyntaxKind.IdentifierToken) && after.Text == "where")))
        {
            return false;
        }

        return MethodName(tokens, partners[i - 1]) >= 0;
    }

    /// <summary>The index of the method name before the '(' at <paramref name="open"/> (skipping type parameters), or -1.</summary>
    private static int MethodName(SyntaxToken[] tokens, int open)
    {
        var n = open - 1;
        if (n >= 0 && tokens[n].IsKind(SyntaxKind.GreaterThanToken))
        {
            for (var depth = 0; n >= 0; n--)
            {
                depth += tokens[n].IsKind(SyntaxKind.GreaterThanToken) ? 1 : tokens[n].IsKind(SyntaxKind.LessThanToken) ? -1 : 0;
                if (depth == 0)
                {
                    break;
                }
            }

            n--;
        }

        return n >= 1 && tokens[n].IsKind(SyntaxKind.IdentifierToken) && !tokens[n - 1].IsKind(SyntaxKind.NewKeyword) && !tokens[n - 1].IsKind(SyntaxKind.DotToken)
            ? n
            : -1;
    }

    /// <summary>
    /// <c>R M(...) uses allocator</c>: the two words go, and <c>[global::__KeenUsesAllocator]</c> goes before the method's
    /// first modifier (after its attributes), so the binder sees the method as it is and the lowering knows it allocates
    /// from its caller's allocator. Both edits stay on their own lines.
    /// </summary>
    private static void DesugarUsesAllocator(SyntaxToken[] tokens, int[] partners, int i, List<TextEdit> edits)
    {
        var name = MethodName(tokens, partners[i - 1]);

        // Back from the name to the token after the previous member or statement: ';', '{', '}', or the ']' of an
        // attribute list (an array rank in the return type, 'int[] M()', is skipped).
        var start = name;
        for (var j = name - 1; j >= 0; j--)
        {
            var kind = tokens[j].Kind();
            if (kind is SyntaxKind.SemicolonToken or SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken)
            {
                break;
            }

            if (kind == SyntaxKind.CloseBracketToken && partners[j] >= 0)
            {
                var before = partners[j] - 1;
                if (before < 0 || tokens[before].Kind() is SyntaxKind.SemicolonToken or SyntaxKind.OpenBraceToken
                    or SyntaxKind.CloseBraceToken or SyntaxKind.CloseBracketToken)
                {
                    break;   // an attribute list: the declaration starts after it
                }

                j = partners[j];
            }

            start = j;
        }

        edits.Add(new TextEdit(new TextSpan(tokens[start].SpanStart, 0), "[global::" + UsesAllocatorAttributeName + "] "));
        edits.Add(new TextEdit(TextSpan.FromBounds(tokens[i - 1].Span.End, tokens[i + 1].Span.End), string.Empty));
    }

    private static bool IsLiteralToken(SyntaxToken token)
        => token.Kind() is SyntaxKind.NumericLiteralToken or SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken
            or SyntaxKind.Utf8StringLiteralToken or SyntaxKind.InterpolatedStringToken or SyntaxKind.SingleLineRawStringLiteralToken
            or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.NullKeyword or SyntaxKind.TrueKeyword or SyntaxKind.FalseKeyword;

    /// <summary>Whether the identifier at <paramref name="i"/> is a member name (<c>x.move</c>, <c>a::move</c>, <c>p->take</c>).</summary>
    private static bool IsMemberName(SyntaxToken[] tokens, int i)
        => Previous(tokens, i).Kind() is SyntaxKind.DotToken or SyntaxKind.ColonColonToken or SyntaxKind.MinusGreaterThanToken;

    private static SyntaxToken Previous(SyntaxToken[] tokens, int i) => i > 0 ? tokens[i - 1] : default;

    /// <summary>For each brace, bracket or parenthesis token, the index of its partner, or -1 when it has none.</summary>
    private static int[] MatchBraces(SyntaxToken[] tokens)
    {
        var partners = new int[tokens.Length];
        Array.Fill(partners, -1);
        foreach (var (openKind, closeKind) in new[]
        {
            (SyntaxKind.OpenBraceToken, SyntaxKind.CloseBraceToken),
            (SyntaxKind.OpenBracketToken, SyntaxKind.CloseBracketToken),
            (SyntaxKind.OpenParenToken, SyntaxKind.CloseParenToken),
        })
        {
            var open = new Stack<int>();
            for (var i = 0; i < tokens.Length; i++)
            {
                if (tokens[i].IsKind(openKind))
                {
                    open.Push(i);
                }
                else if (tokens[i].IsKind(closeKind) && open.Count > 0)
                {
                    var partner = open.Pop();
                    partners[partner] = i;
                    partners[i] = partner;
                }
            }
        }

        return partners;
    }

    /// <summary>For each token, the index of the innermost '{' it is inside, or -1.</summary>
    private static int[] EnclosingBraces(SyntaxToken[] tokens)
    {
        var enclosing = new int[tokens.Length];
        var open = new Stack<int>();
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i].IsKind(SyntaxKind.CloseBraceToken) && open.Count > 0)
            {
                open.Pop();
            }

            enclosing[i] = open.Count > 0 ? open.Peek() : -1;
            if (tokens[i].IsKind(SyntaxKind.OpenBraceToken))
            {
                open.Push(i);
            }
        }

        return enclosing;
    }

    /// <summary>
    /// Whether the '{' at <paramref name="brace"/> opens a class, struct, interface or record body: its header (back to the
    /// previous ';', '{' or '}', skipping attributes) has one of those keywords before any '('.
    /// </summary>
    private static bool IsTypeBody(SyntaxToken[] tokens, int brace)
    {
        var typeKeyword = false;
        var brackets = 0;
        for (var j = brace - 1; j >= 0; j--)
        {
            var kind = tokens[j].Kind();
            if (kind == SyntaxKind.CloseBracketToken)
            {
                brackets++;
                continue;
            }

            if (kind == SyntaxKind.OpenBracketToken)
            {
                brackets--;
                continue;
            }

            if (brackets > 0)
            {
                continue;
            }

            if (kind is SyntaxKind.SemicolonToken or SyntaxKind.OpenBraceToken or SyntaxKind.CloseBraceToken)
            {
                break;
            }

            if (kind is SyntaxKind.ClassKeyword or SyntaxKind.StructKeyword or SyntaxKind.InterfaceKeyword or SyntaxKind.RecordKeyword)
            {
                typeKeyword = true;
            }
            else if (kind == SyntaxKind.OpenParenToken)
            {
                typeKeyword = false;   // the keyword came after a '(': a constraint ('where T : class'), not a declaration
            }
            else if (kind == SyntaxKind.EqualsGreaterThanToken)
            {
                return false;
            }
        }

        return typeKeyword;
    }

    private static Diagnostic Error(DiagnosticDescriptor descriptor, SourceText source, string path, TextSpan span, string message)
        => Diagnostic.Create(descriptor, Location.Create(path, span, source.Lines.GetLinePositionSpan(span)), message);
}

/// <summary>A replacement of <see cref="Span"/> in the original text by <see cref="NewText"/>.</summary>
public readonly record struct TextEdit(TextSpan Span, string NewText);

/// <summary>The desugared text of one <c>.ks</c> file, and the way back to the original positions.</summary>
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

    /// <summary>The <c>.ks</c> file's path.</summary>
    public string Path { get; }

    /// <summary>The <c>.ks</c> source.</summary>
    public SourceText Original { get; }

    /// <summary>The desugared C#: the same lines as the source, with Keen# forms replaced.</summary>
    public string Text { get; }

    /// <summary>KEEN001 errors found while desugaring.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>The position in the <c>.ks</c> source that a position in <see cref="Text"/> came from.</summary>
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

    /// <summary>The <c>.ks</c> location of a span of <see cref="Text"/>.</summary>
    public Location ToOriginalLocation(TextSpan span)
    {
        var start = ToOriginal(span.Start);
        var end = Math.Max(start, ToOriginal(span.End));
        var original = TextSpan.FromBounds(start, end);
        return Location.Create(Path, original, Original.Lines.GetLinePositionSpan(original));
    }
}
