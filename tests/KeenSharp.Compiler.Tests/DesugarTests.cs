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
    // Phase 2: the operand may be an element or a call; the lowering decides whether it can be moved from.
    [InlineData("Send(move items[i]);", "Send(global::__KeenMarkers.Move(items[i]));")]
    [InlineData("a[0] = take a[i + 1];", "a[0] = global::__KeenMarkers.Take(a[i + 1]);")]
    [InlineData("x = take LineAt(i).Cells;", "x = global::__KeenMarkers.Take(LineAt(i).Cells);")]
    [InlineData("x = take a[move i];", "x = global::__KeenMarkers.Take(a[global::__KeenMarkers.Move(i)]);")]
    public void Move_And_Take(string keen, string expected)
        => Assert.Equal(expected, Desugar(keen));

    [Theory]
    // In a class or struct body, 'using' declares an allocator field.
    [InlineData("class C { using new Pool<int>(4, 8); }", "class C { [global::__KeenAllocator] Pool<int> __keenAlloc0 = new Pool<int>(4, 8); }")]
    [InlineData("struct S { using Pool<int> pool; }", "struct S { [global::__KeenAllocator] Pool<int> pool; }")]
    [InlineData("[A(1)] public sealed class C : I { using Pool<byte> p = new(1); }", "[A(1)] public sealed class C : I { [global::__KeenAllocator] Pool<byte> p = new(1); }")]
    // In a block, the unnamed form becomes a using declaration; the named one already is one.
    [InlineData("void M() { using new Pool<int>(4); }", "void M() { using var __keenAlloc0 = new Pool<int>(4); }")]
    [InlineData("void M() where T : class { using Pool<int> p = new(4); }", "void M() where T : class { using Pool<int> p = new(4); }")]
    // Using directives and statements are untouched.
    [InlineData("using System; namespace N { using X = Y; }", "using System; namespace N { using X = Y; }")]
    [InlineData("void M() { using (var s = Open()) { } using var t = Open(); }", "void M() { using (var s = Open()) { } using var t = Open(); }")]
    public void Allocator_Declarations(string keen, string expected)
        => Assert.Equal(expected, Desugar(keen));

    [Theory]
    [InlineData("var a = new(pool) byte[n];", "var a = global::__KeenMarkers.NewIn(pool, new byte[n]);")]
    [InlineData("var a = new(this.pools.Large) Line[n][];", "var a = global::__KeenMarkers.NewIn(this.pools.Large, new Line[n][]);")]
    [InlineData("var a = new(p) List<int>[2];", "var a = global::__KeenMarkers.NewIn(p, new List<int>[2]);")]
    [InlineData("Point p = new(1, 2); var q = new() { X = 1 };", "Point p = new(1, 2); var q = new() { X = 1 };")]
    public void New_From_An_Allocator(string keen, string expected)
        => Assert.Equal(expected, Desugar(keen));

    [Theory]
    [InlineData("public R Build(move this) { }", "public R Build(global::__KeenThis __keenThis = default) { }")]
    [InlineData("public B Url(move this, string u) => this;", "public B Url(string u, global::__KeenThis __keenThis = default) => this;")]
    [InlineData("T Open<T>(move this) where T : new() { }", "T Open<T>(global::__KeenThis __keenThis = default) where T : new() { }")]
    public void Consuming_Methods(string keen, string expected)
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
    [InlineData("Send(move new Frame());", "move new", "A temporary")]
    [InlineData("var x = take this;", "take this", "first parameter of a method")]
    [InlineData("Send(move this);", "move this", "consuming method")]
    [InlineData("gc { a();", "gc", "no closing")]
    [InlineData("class C { using new; }", "using", "An allocator declaration")]
    [InlineData("class C { R M(move this, params int[] x) { } }", "move this", "'params'")]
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
