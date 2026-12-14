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
    public async Task An_Allocator_Field_Serves_New_Arrays_That_Name_It()
        => Assert.Equal("1,0,0", await RunAsync("""
            public class Buffers
            {
                Pool<byte> pool = new(capacity: 2, slotLength: 16);
                private byte[] _current;
                private byte[] _plain;

                public void Fill(int n) => _current = new(pool) byte[n];
                public void Plain(int n) => _plain = new byte[n];   // plain 'new' is the GC heap, pool or no pool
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
                    buffers.Plain(4);
                    var c = buffers.InUse - 1;
                    return a + "," + b + "," + c;
                }
            }
            """));

    [Fact]
    public async Task An_Allocator_Local_Drops_At_The_End_Of_Its_Block_After_What_Came_From_It()
        => Assert.Equal("2,0", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    int inUse, after;
                    {
                        var pool = new Pool<int>(capacity: 2, slotLength: 4);
                        var a = new(pool) int[4];
                        var b = new(pool) int[2];
                        inUse = pool.InUse;
                        a[0] = b.Length;
                    }
                    {
                        using var pool = new Pool<int>(capacity: 1, slotLength: 4);   // 'using' still compiles: redundant
                        after = pool.InUse;
                    }
                    return inUse + "," + after;
                }
            }
            """));

    [Fact]
    public async Task Each_Allocation_Names_Its_Pool()
        => Assert.Equal("1,1,4", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    var other = new Pool<long>(capacity: 1, slotLength: 4);
                    string result;
                    {
                        var mine = new Pool<long>(capacity: 1, slotLength: 8);
                        var a = new(mine) long[3];
                        var b = new(other) long[4];
                        result = mine.InUse + "," + other.InUse + "," + b.Length;
                    }
                    return result;
                }
            }
            """));

    /// <summary>
    /// <c>Span&lt;T&gt; buf = new(pool) T[n];</c>: the buffer's owner is hidden (a token), and the compiler returns the
    /// buffer at the end of the block, on every path out of it, exceptions included.
    /// </summary>
    [Fact]
    public async Task A_Span_From_A_Pool_Is_Returned_At_The_End_Of_The_Block_And_On_An_Exception()
        => Assert.Equal("1,0,0,0", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    var pool = new Pool<byte>(capacity: 1, slotLength: 16);
                    int during;
                    {
                        Span<byte> buf = new(pool) byte[8];
                        buf.Fill(7);
                        during = pool.InUse;
                    }
                    var after = pool.InUse;
                    try
                    {
                        Fail(ref pool, 4);
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    var afterThrow = pool.InUse;
                    for (var i = 0; i < 3; i++)
                    {
                        Span<byte> again = new(pool) byte[16];   // capacity 1: only works if each pass returns it
                        again[0] = (byte)i;
                        if (i == 1)
                        {
                            continue;
                        }
                    }

                    return during + "," + after + "," + afterThrow + "," + pool.InUse;
                }

                static void Fail(ref Pool<byte> pool, int n)
                {
                    Span<byte> buf = new(pool) byte[n];
                    buf[0] = 1;
                    throw new InvalidOperationException("after renting");
                }
            }
            """));

    [Fact]
    public async Task A_Span_From_A_Generic_Pool_Parameter_Takes_Either_Backing()
        => Assert.Equal("12,12,0,0", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    var managed = new Pool<int>(capacity: 1, slotLength: 4);
                    var native = new KeenSharp.Native.NativePool<int>(capacity: 1, slotLength: 4);
                    return Sum(ref managed) + "," + Sum(ref native) + "," + managed.InUse + "," + native.InUse;
                }

                static int Sum<TPool>(ref TPool pool)
                    where TPool : struct, IBufferPool<int>
                {
                    Span<int> numbers = new(pool) int[4];
                    numbers.Fill(3);
                    var sum = 0;
                    foreach (var n in numbers)
                    {
                        sum += n;
                    }

                    return sum;
                }
            }
            """));

    [Fact]
    public void A_Span_From_A_Pool_Lowers_To_Rent_And_A_Return_In_A_Finally()
    {
        var lowered = Keen.LowerText("""
            using System;
            using KeenSharp;

            public static class T
            {
                public static int Run(ref Pool<byte> pool)
                {
                    Span<byte> buf = new(pool) byte[8];
                    return buf.Length;
                }
            }
            """);
        Assert.Contains("scoped Span<byte> buf = pool.Rent(8, out var __keenBuf0);", lowered);
        Assert.Contains("pool.Return(__keenBuf0);", lowered);
    }

    [Fact]
    public async Task A_Span_From_An_Arena_Is_Freed_With_It()
        => Assert.Equal("12,0", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    var arena = new Arena();
                    Span<int> numbers = new(arena) int[3];
                    numbers.Fill(4);
                    var sum = numbers[0] + numbers[1] + numbers[2];
                    arena.Reset();
                    return sum + "," + arena.Allocated;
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
