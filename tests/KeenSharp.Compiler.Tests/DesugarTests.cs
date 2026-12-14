using System.Linq;

namespace KeenSharp.Compiler.Tests;

/// <summary>The token-level desugaring of <c>move</c>, <c>take</c> and <c>gc { }</c>, as golden text.</summary>
public class DesugarTests
{
    private static string Desugar(string text)
    {
        var result = Desugarer.Desugar(text, "Test.keen");
        Assert.Empty(result.Diagnostics);
        return result.Text;
    }

    [Theory]
    [InlineData("Send(move frame);", "Send(global::__KeenMarkers.Move(frame));")]
    [InlineData("var b = move a;", "var b = global::__KeenMarkers.Move(a);")]
    [InlineData("return move a;", "return global::__KeenMarkers.Move(a);")]
    [InlineData("q.Enqueue(move this.frame);", "q.Enqueue(global::__KeenMarkers.Move(this.frame));")]
    [InlineData("var old = take this.buffer;", "var old = global::__KeenMarkers.Take(this.buffer);")]
    [InlineData("var old = take _buffer;", "var old = global::__KeenMarkers.Take(_buffer);")]
    [InlineData("x = take a.b.c;", "x = global::__KeenMarkers.Take(a.b.c);")]
    [InlineData("Pair(move a, move b);", "Pair(global::__KeenMarkers.Move(a), global::__KeenMarkers.Move(b));")]
    public void Move_And_Take(string keen, string expected)
        => Assert.Equal(expected, Desugar(keen));

    [Fact]
    public void Gc_Block_In_A_Statement_List_Loses_Its_Braces()
        => Assert.Equal(
            """
            {
                global::KeenSharp.Gc.Begin();  var client = new HttpClient(); global::KeenSharp.Gc.End();
                client.Send();
            }
            """,
            Desugar("""
            {
                gc { var client = new HttpClient(); }
                client.Send();
            }
            """));

    [Fact]
    public void Gc_Block_Over_Several_Lines_Keeps_Its_Lines()
        => Assert.Equal(
            "global::KeenSharp.Gc.Begin(); \n    var a = new A();\n    if (x) { a.B(); }\nglobal::KeenSharp.Gc.End();",
            Desugar("gc {\n    var a = new A();\n    if (x) { a.B(); }\n}"));

    [Fact]
    public void Gc_Block_As_An_Embedded_Statement_Keeps_Its_Braces()
        => Assert.Equal(
            "if (debug)  { global::KeenSharp.Gc.Begin(); Log(x.ToString()); global::KeenSharp.Gc.End(); }",
            Desugar("if (debug) gc { Log(x.ToString()); }"));

    [Fact]
    public void Nested_Gc_Blocks()
        => Assert.Equal(
            "global::KeenSharp.Gc.Begin();  global::KeenSharp.Gc.Begin();  a(); global::KeenSharp.Gc.End(); b(); global::KeenSharp.Gc.End();",
            Desugar("gc { gc { a(); } b(); }"));

    [Theory]
    [InlineData("""var s = "move x and take this.f";""")]
    [InlineData("""var s = $"gc {{ {move} }}";""")]
    [InlineData(""""var s = """move x"""; """")]
    [InlineData("// move x, take this.f, gc { }")]
    [InlineData("/* move x */ int y;")]
    [InlineData("/// <summary>move x</summary>")]
    [InlineData("var c = 'm';")]
    public void Strings_And_Comments_Are_Untouched(string keen)
        => Assert.Equal(keen, Desugar(keen));

    [Fact]
    public void Disabled_Code_Is_Untouched()
    {
        var keen = """
            #if NEVER
            Send(move frame);
            #endif
            """;
        Assert.Equal(keen, Desugar(keen));
    }

    [Theory]
    [InlineData("var move = 1; var take = move + 1;")]
    [InlineData("int gc = 0; gc++;")]
    [InlineData("x.move(a); y.take = 2; z.gc();")]
    [InlineData("move(a); take(b);")]
    [InlineData("var o = new gc { A = 1 };")]
    [InlineData("var x = @move;")]
    public void Contextual_Keywords_Stay_Identifiers_Elsewhere(string keen)
        => Assert.Equal(keen, Desugar(keen));

    [Fact]
    public void Line_Structure_Is_Preserved()
    {
        var keen = """
            class C
            {
                void M()
                {
                    gc { var a = new A(); }
                    Send(move a);
                    var b = take this.f;
                }
            }
            """;
        Assert.Equal(keen.Split('\n').Length, Desugar(keen).Split('\n').Length);
    }

    [Fact]
    public void Positions_Map_Back_To_The_Source()
    {
        var keen = "Send(move frame); var x = 1;";
        var result = Desugarer.Desugar(keen, "Test.keen");
        var desugared = result.Text;
        Assert.Equal(keen.IndexOf("frame"), result.ToOriginal(desugared.IndexOf("frame")));
        Assert.Equal(keen.IndexOf("var x"), result.ToOriginal(desugared.IndexOf("var x")));
        Assert.Equal(keen.IndexOf("move"), result.ToOriginal(desugared.IndexOf("global::")));
    }

    [Theory]
    [InlineData("Send(move GetFrame());", "move GetFrame(", "a call")]
    [InlineData("Send(move frames[0]);", "move frames[", "an element access")]
    [InlineData("Send(move new Frame());", "move new", "A temporary")]
    [InlineData("var x = take this;", "take this", "not supported yet")]
    [InlineData("gc { a();", "gc", "no closing")]
    public void Malformed_Forms_Are_KEEN001(string keen, string at, string message)
    {
        var result = Desugarer.Desugar(keen, "Test.keen");
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("KEEN001", diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
        var span = diagnostic.Location.GetLineSpan();
        Assert.Equal("Test.keen", span.Path);
        Assert.Equal(keen.IndexOf(at), span.StartLinePosition.Character);
    }
}
