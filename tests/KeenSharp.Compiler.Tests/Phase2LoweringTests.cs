using System.Threading.Tasks;
using KeenSharp.Compiler.Tests.Infrastructure;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// Lowering rules 5-8 and 10 (phase 2), observed at run time, like <see cref="LoweringTests"/>: each program is
/// lowered, compiled, checked by Patina strict (which must report nothing), then run. Owned values log their drops.
/// </summary>
public class Phase2LoweringTests
{
    private const string Prelude = """
        using System;
        using System.Buffers;
        using System.Collections.Generic;
        using System.IO;
        using KeenSharp;

        public static class Log
        {
            public static readonly List<string> Lines = new();
            public static void Add(string line) => Lines.Add(line);
            public static string Flush() { var text = string.Join(",", Lines); Lines.Clear(); return text; }
        }

        public class Res
        {
            private readonly string _name;
            public Res(string name) { _name = name; }
            public string Name => _name;
            public void Dispose() => Log.Add("drop " + _name);
        }

        """;

    private static async Task<string> RunAsync(string program, params string[] csharp)
    {
        var built = Keen.Build(Prelude + program, csharp);
        var patina = await Keen.PatinaAsync(built);
        Assert.True(patina.IsEmpty, "Patina false positives:\n" + string.Join("\n", patina) + "\n\n" + built.Text);
        return (string)Keen.Run(built, "T", "Run")!;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Owned structs (rule 5)
    // -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_Owned_Struct_Drops_Its_Fields_At_Scope_End()
        => Assert.Equal("body,drop b,drop a", await RunAsync("""
            public struct Pair
            {
                public Res First;
                public Res Second;
                public int Count;
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var pair = new Pair { First = new Res("a"), Second = new Res("b"), Count = 2 };
                        Log.Add("body");
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task An_Owned_Struct_Moves_Like_Any_Owned_Value()
        => Assert.Equal("kept a,drop a,after", await RunAsync("""
            public struct Holder
            {
                public Res Value;
                public Holder(Res value) => Value = move value;
            }

            public static class T
            {
                static void Keep(Holder h) => Log.Add("kept " + h.Value.Name);

                public static string Run()
                {
                    {
                        var h = new Holder(new Res("a"));
                        Keep(move h);
                    }
                    Log.Add("after");
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task A_Struct_Without_Owned_Fields_Stays_Plain()
        => Assert.Equal("3", await RunAsync("""
            public struct Point
            {
                public int X;
                public int Y;
            }

            public static class T
            {
                public static string Run()
                {
                    var p = new Point { X = 1, Y = 2 };
                    var q = p;
                    return (q.X + p.Y).ToString();
                }
            }
            """));

    // -----------------------------------------------------------------------------------------------------------------
    // Owned arrays (rules 6 and 8, default allocator)
    // -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task An_Array_Local_Is_Rented_And_Returned()
        => Assert.Equal("6,True", await RunAsync("""
            public static class T
            {
                static int Sum(in int[] values)
                {
                    var sum = 0;
                    foreach (var v in values)
                        sum += v;
                    return sum;
                }

                public static string Run()
                {
                    var values = new int[3];
                    for (var i = 0; i < values.Length; i++)
                        values[i] = i + 1;
                    return Sum(in values) + "," + (values.AsSpan(1, 2)[1] == 3);
                }
            }
            """));

    [Fact]
    public async Task An_Array_Of_Owned_Values_Drops_Them()
        => Assert.Equal("body,drop a,drop c", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    {
                        var items = new Res[3];
                        items[0] = new Res("a");
                        items[2] = new Res("c");
                        Log.Add("body");
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Overwriting_An_Element_Of_An_Owner_Array_Drops_The_Old_Value()
        => Assert.Equal("drop a,set,drop b", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    {
                        var items = new Res[1];
                        items[0] = new Res("a");
                        items[0] = new Res("b");
                        Log.Add("set");
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Take_Moves_An_Element_Out()
        => Assert.Equal("moved,drop a", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    {
                        var items = new Res[2];
                        items[0] = new Res("a");
                        items[1] = take items[0];
                        Log.Add("moved");
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task An_Array_Field_Is_Dropped_With_Its_Owner_And_Replaced_On_Assignment()
        => Assert.Equal("drop a,replaced,drop b", await RunAsync("""
            public class Shelf
            {
                private Res[] _items;
                public Shelf(int n) { _items = new Res[n]; }
                public void Put(int i, Res r) => _items[i] = move r;
                public void Reset(int n) => _items = new Res[n];
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var shelf = new Shelf(2);
                        shelf.Put(0, new Res("a"));
                        shelf.Reset(1);
                        Log.Add("replaced");
                        shelf.Put(0, new Res("b"));
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task An_Array_Can_Be_Returned_And_Passed_By_Value()
        => Assert.Equal("4", await RunAsync("""
            public static class T
            {
                static byte[] Make(int n)
                {
                    var bytes = new byte[n];
                    bytes[n - 1] = 4;
                    return bytes;
                }

                static int Last(byte[] bytes) => bytes[bytes.Length - 1];

                public static string Run()
                {
                    var bytes = Make(3);
                    return Last(move bytes).ToString();
                }
            }
            """));

    [Fact]
    public async Task Gc_Arrays_From_CSharp_Stay_Arrays()
        => Assert.Equal("3", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    var parts = Other.Parts();
                    int[] literal = { 1, 2 };
                    return (parts.Length + literal.Length - 1).ToString();
                }
            }
            """, "public static class Other { public static string[] Parts() => new[] { \"a\", \"b\" }; }"));

    // -----------------------------------------------------------------------------------------------------------------
    // Allocators (rules 7 and 8)
    // -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Class_Allocator_Serves_New_Arrays()
        => Assert.Equal("1,0", await RunAsync("""
            public class Buffers
            {
                using Pool<byte> pool = new(capacity: 2, slotLength: 16);
                private byte[] _current;

                public void Fill(int n) => _current = new byte[n];
                public int InUse => pool.InUse;
            }

            public static class T
            {
                public static string Run()
                {
                    var buffers = new Buffers();
                    buffers.Fill(8);
                    var a = buffers.InUse;
                    buffers.Fill(4);
                    var b = buffers.InUse - 1;
                    return a + "," + b;
                }
            }
            """));

    [Fact]
    public async Task An_Unnamed_Class_Allocator_Serves_New_Arrays()
        => Assert.Equal("8,16", await RunAsync("""
            public class Frames
            {
                using new Pool<byte>(capacity: 2, slotLength: 16);
                private byte[] _frame;
                public Frames() { _frame = new byte[8]; }
                public int Length => _frame.Length;
            }

            public static class T
            {
                public static string Run()
                {
                    var frames = new Frames();
                    var big = new byte[16];
                    return frames.Length + "," + big.Length;
                }
            }
            """));

    [Fact]
    public async Task A_Block_Allocator_Serves_The_Rest_Of_The_Block_And_Drops_Last()
        => Assert.Equal("2,0", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    int inUse, after;
                    {
                        using Pool<int> pool = new(capacity: 2, slotLength: 4);
                        var a = new int[4];
                        var b = new int[2];
                        inUse = pool.InUse;
                        a[0] = b.Length;
                    }
                    {
                        using var pool = new Pool<int>(capacity: 1, slotLength: 4);
                        after = pool.InUse;
                    }
                    return inUse + "," + after;
                }
            }
            """));

    [Fact]
    public async Task An_Unnamed_Block_Allocator_And_An_Explicit_Allocator()
        => Assert.Equal("1,1,4", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    var other = new Pool<long>(capacity: 1, slotLength: 4);
                    string result;
                    {
                        using new Pool<long>(capacity: 1, slotLength: 8);
                        var a = new long[3];
                        var b = new(other) long[4];
                        result = "1," + other.InUse + "," + b.Length;
                    }
                    return result;
                }
            }
            """));

    /// <summary>
    /// A static allocator lives for the whole app (design.md's AppPools): the lowering marks the field [Owns], so Patina
    /// doesn't report the pool escaping to a static, and <c>new(Pools.Longs) long[n]</c> allocates from it.
    /// </summary>
    [Fact]
    public async Task A_Static_Allocator_Is_Owned_By_Its_Field()
        => Assert.Equal("1,0", await RunAsync("""
            public static class Pools
            {
                public static Pool<long> Longs = new(capacity: 2, slotLength: 4);
            }

            public static class T
            {
                public static string Run()
                {
                    string inUse;
                    {
                        var a = new(Pools.Longs) long[3];
                        inUse = Pools.Longs.InUse.ToString();
                    }
                    return inUse + "," + Pools.Longs.InUse;
                }
            }
            """));

    // -----------------------------------------------------------------------------------------------------------------
    // Consuming methods (rule 10): [ConsumesThis]
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A <c>[ConsumesThis]</c> method drops its receiver when it returns, once: the call moves the local with a clearing
    /// move, so its own drop at the end of the block finds it empty. <c>(move c).Build()</c> still works.
    /// </summary>
    [Fact]
    public async Task A_Consuming_Method_Drops_Its_Receiver()
        => Assert.Equal("build a,drop a,build c,drop c,after", await RunAsync("""
            public class Builder
            {
                private Res _part;

                public Builder(string name) => _part = new Res(name);

                [Patina.ConsumesThis]
                public string Build()
                {
                    Log.Add("build " + _part.Name);
                    return _part.Name;
                }
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var b = new Builder("a");
                        b.Build();
                    }
                    {
                        var c = new Builder("c");
                        (move c).Build();
                    }
                    Log.Add("after");
                    return Log.Flush();
                }
            }
            """));

    /// <summary>An owned struct's <c>[ConsumesThis]</c> method drops the receiver too; the caller's copy is left empty.</summary>
    [Fact]
    public async Task A_Consuming_Method_On_An_Owned_Struct()
        => Assert.Equal("complete h,drop h,after", await RunAsync("""
            public struct Handle
            {
                public Res Part;

                public Handle(string name) => Part = new Res(name);

                [Patina.ConsumesThis]
                public string Complete()
                {
                    Log.Add("complete " + Part.Name);
                    return Part.Name;
                }
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var h = new Handle("h");
                        h.Complete();
                    }
                    Log.Add("after");
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task A_Consuming_Method_That_Takes_Its_Fields_Hands_Them_On()
        => Assert.Equal("built x,drop x,built y,drop y", await RunAsync("""
            public class Request
            {
                private Res _body;
                public Request(Res body) => _body = move body;
                public string Name => _body.Name;
            }

            public class RequestBuilder
            {
                private Res? _body;

                public RequestBuilder Body(string name)
                {
                    _body = new Res(name);
                    return this;
                }

                [Patina.ConsumesThis] public Request Build() => new Request(take _body!);
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var request = new RequestBuilder().Body("x").Build();
                        Log.Add("built " + request.Name);
                    }
                    {
                        var b = new RequestBuilder();
                        b.Body("y");                // a borrow of 'b' ([ReturnsThis], inferred)
                        var request = b.Build();
                        Log.Add("built " + request.Name);
                    }
                    return Log.Flush();
                }
            }
            """));

    // -----------------------------------------------------------------------------------------------------------------
    // IDisposable values the code creates
    // -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Created_Disposable_Is_Dropped_And_A_Parameter_Is_Borrowed()
        => Assert.Equal("False,True", await RunAsync("""
            public static class T
            {
                static bool Peek(Stream s) => s.CanRead;

                public static string Run()
                {
                    Stream kept;
                    var stillOpen = false;
                    {
                        var stream = new MemoryStream();
                        stillOpen = Peek(stream);
                        kept = stream;
                    }
                    return kept.CanRead + "," + stillOpen;
                }
            }
            """));

    [Fact]
    public async Task An_IMemoryOwner_From_CSharp_Is_Owned()
        => Assert.Equal("disposed", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    {
                        var owner = Other.Rent();
                        owner.Memory.Span[0] = 1;
                    }
                    return Other.Disposed ? "disposed" : "leaked";
                }
            }
            """, """
            using System;
            using System.Buffers;
            public static class Other
            {
                public static bool Disposed;
                public static IMemoryOwner<byte> Rent() => new Owner();
                private sealed class Owner : IMemoryOwner<byte>
                {
                    public Memory<byte> Memory { get; } = new byte[4];
                    public void Dispose() => Disposed = true;
                }
            }
            """));
}
