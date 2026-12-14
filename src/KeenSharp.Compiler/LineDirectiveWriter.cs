using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace KeenSharp.Compiler;

/// <summary>
/// Prints a lowered tree with classic <c>#line N "file.keen"</c> directives, so the compiler, Patina and the debugger
/// see each line of generated code at the <c>.keen</c> line it came from.
/// </summary>
/// <remarks>
/// <para>
/// Every token copied from the source carries its <c>.keen</c> line and column (<see cref="Lowerer.LineAnnotationKind"/>).
/// The writer tracks what the last directive maps the current line to, and writes a new directive only when a token
/// would otherwise land on the wrong line. When the token isn't at the start of a line, the writer breaks the line
/// first and pads the token to its original column, so diagnostics keep their columns too.
/// </para>
/// <para>
/// Code the lowering wrote with no source of its own (the <c>try</c> and <c>finally</c> around owned locals) starts a line
/// under <c>#line hidden</c>: no sequence points for the debugger, and no misleading location for a diagnostic. The
/// drops themselves map to the closing brace of their scope, where the value goes out of scope.
/// </para>
/// </remarks>
internal static class LineDirectiveWriter
{
    public static string Write(SyntaxNode root, string keenPath, string newLine)
    {
        var writer = new State(keenPath, newLine);
        foreach (var token in root.DescendantTokens(descendIntoTrivia: false))
        {
            writer.WriteToken(token);
        }

        return writer.ToString();
    }

    private sealed class State(string path, string newLine)
    {
        private readonly StringBuilder _text = new();
        private int _line;            // 0-based index of the line being written
        private bool _mapped;         // a '#line N' is in effect
        private bool _hidden;         // '#line hidden' is in effect
        private int _directiveLine;   // the generated line right after the last '#line N'
        private int _mappedLine;      // the .keen line that '#line N' maps it to

        public void WriteToken(SyntaxToken token)
        {
            var leading = token.LeadingTrivia.ToFullString();
            var lastBreak = leading.LastIndexOf('\n');
            var before = lastBreak >= 0 ? leading[..(lastBreak + 1)] : string.Empty;
            var indent = lastBreak >= 0 ? leading[(lastBreak + 1)..] : leading;
            Append(before);

            if (!token.IsKind(SyntaxKind.EndOfFileToken))
            {
                var atLineStart = _text.Length == 0 || _text[^1] == '\n';
                if (!atLineStart && token.HasAnnotations(Lowerer.StartsLineKind))
                {
                    Append(newLine);
                    atLineStart = true;
                }

                if (Lowerer.AnnotatedPosition(token) is var (line, column))
                {
                    if (!_mapped || _hidden || _mappedLine + (_line - _directiveLine) != line)
                    {
                        if (!atLineStart)
                        {
                            Append(newLine);
                            indent = new string(' ', column);
                        }

                        Append($"#line {line} \"{path}\"{newLine}");
                        _mapped = true;
                        _hidden = false;
                        _directiveLine = _line;
                        _mappedLine = line;
                    }
                }
                else if (atLineStart && !_hidden && token.Span.Length > 0)
                {
                    Append("#line hidden" + newLine);
                    _hidden = true;
                }
            }

            Append(indent);
            Append(token.Text);
            Append(token.TrailingTrivia.ToFullString());
        }

        public override string ToString() => _text.ToString();

        private void Append(string text)
        {
            _text.Append(text);
            foreach (var c in text)
            {
                if (c == '\n')
                {
                    _line++;
                }
            }
        }
    }
}
