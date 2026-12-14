using System.Linq;

namespace KeenSharp.Compiler.Tests;

/// <summary>The token-level desugaring of <c>move</c>, <c>take</c>, allocators and consuming methods, as golden text.</summary>
public class DesugarTests
{
    private static string Desugar(string text)
    {
        var result = Desugarer.Desugar(text, "Test.ks");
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
    // Phase 3: an object from an allocator.
    [InlineData("var n = new(arena) Node(1, null);", "var n = global::__KeenMarkers.NewObjectIn(arena, new Node(1, null));")]
    [InlineData("var n = new(this.scratch) N.Node<int>(a, f(b));", "var n = global::__KeenMarkers.NewObjectIn(this.scratch, new N.Node<int>(a, f(b)));")]
    public void New_From_An_Allocator(string keen, string expected)
        => Assert.Equal(expected, Desugar(keen));

    [Theory]
    [InlineData("static Node Make(int d) uses allocator => new Node(d);", "[global::__KeenUsesAllocator] static Node Make(int d) => new Node(d);")]
    [InlineData("[Pure] public int[] Make<T>(T d) uses allocator where T : struct { }", "[Pure] [global::__KeenUsesAllocator] public int[] Make<T>(T d) where T : struct { }")]
    [InlineData("class C { int x; Node M() uses allocator; }", "class C { int x; [global::__KeenUsesAllocator] Node M(); }")]
    [InlineData("void Run() { var a = 1; Node Make() uses allocator { return new Node(a); } }", "void Run() { var a = 1; [global::__KeenUsesAllocator] Node Make() { return new Node(a); } }")]
    // 'uses' elsewhere is an identifier.
    [InlineData("var uses = 1; Count(uses, allocator);", "var uses = 1; Count(uses, allocator);")]
    public void Uses_Allocator(string keen, string expected)
        => Assert.Equal(expected, Desugar(keen));

    [Fact]
    public void Uses_Allocator_On_Its_Own_Line_Keeps_The_Lines()
    {
        const string keen = "class C\n{\n    public static Node Make(int d) uses allocator\n        => new Node(d);\n}\n";
        var text = Desugar(keen);
        Assert.Equal(keen.Split('\n').Length, text.Split('\n').Length);
        Assert.Equal("class C\n{\n    [global::__KeenUsesAllocator] public static Node Make(int d)\n        => new Node(d);\n}\n", text);
    }

    /// <summary>
    /// <c>move this</c> as a parameter was an earlier draft's consuming method. It is KEEN001 now, naming the attribute
    /// that replaced it, and it is removed so the rest of the file still binds.
    /// </summary>
    [Theory]
    [InlineData("public R Build(move this) { }", "public R Build() { }", "write '[ConsumesThis] public R Build()'")]
    [InlineData("public B Url(move this, string u) => this;", "public B Url(string u) => this;", "write '[ConsumesThis] public R Url(...)'")]
    [InlineData("T Open<T>(move this) where T : new() { }", "T Open<T>() where T : new() { }", "write '[ConsumesThis] public R Open()'")]
    public void Move_This_Parameters_Are_KEEN001_Pointing_At_ConsumesThis(string keen, string expected, string message)
    {
        var result = Desugarer.Desugar(keen, "Test.ks");
        Assert.Equal(expected, result.Text);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("KEEN001", diagnostic.Id);
        Assert.StartsWith("'move this' was replaced by the [ConsumesThis] attribute: ", diagnostic.GetMessage());
        Assert.Contains(message, diagnostic.GetMessage());
        Assert.Equal(keen.IndexOf("move this"), diagnostic.Location.GetLineSpan().StartLinePosition.Character);
    }

    [Theory]
    [InlineData("""var s = "move x and take this.f";""")]
    [InlineData("""var s = $"move {{ {take} }}";""")]
    [InlineData(""""var s = """move x"""; """")]
    [InlineData("// move x, take this.f")]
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
    [InlineData("gc { a(); }")]
    [InlineData("if (debug) gc { Log(x); }")]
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
                    var a = new A();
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
        var result = Desugarer.Desugar(keen, "Test.ks");
        var desugared = result.Text;
        Assert.Equal(keen.IndexOf("frame"), result.ToOriginal(desugared.IndexOf("frame")));
        Assert.Equal(keen.IndexOf("var x"), result.ToOriginal(desugared.IndexOf("var x")));
        Assert.Equal(keen.IndexOf("move"), result.ToOriginal(desugared.IndexOf("global::")));
    }

    [Theory]
    [InlineData("Send(move new Frame());", "move new", "A temporary")]
    [InlineData("var x = take this;", "take this", "[ConsumesThis]")]
    [InlineData("Send(move this);", "move this", "[ConsumesThis]")]
    [InlineData("class C { using new; }", "using", "An allocator declaration")]
    [InlineData("class C { R M(move this, params int[] x) { } }", "move this", "write '[ConsumesThis] public R M(...)'")]
    public void Malformed_Forms_Are_KEEN001(string keen, string at, string message)
    {
        var result = Desugarer.Desugar(keen, "Test.ks");
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("KEEN001", diagnostic.Id);
        Assert.Contains(message, diagnostic.GetMessage());
        var span = diagnostic.Location.GetLineSpan();
        Assert.Equal("Test.ks", span.Path);
        Assert.Equal(keen.IndexOf(at), span.StartLinePosition.Character);
    }
}
