using System.Threading.Tasks;
using KeenSharp.Compiler.Tests.Infrastructure;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// Lowering rules 1-5 and 9, observed at run time: each program is lowered, compiled, checked by Patina strict (which
/// must report nothing: the lowering may not cause false positives), then run. Owned values log their drops.
/// </summary>
public class LoweringTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using KeenSharp;

        public static class Log
        {
            public static readonly List<string> Lines = new();
            public static void Add(string line) => Lines.Add(line);
            public static string Flush() { var text = string.Join(",", Lines); Lines.Clear(); return text; }
        }

        // An owned class (declared in a .keen file) whose drop is visible.
        public class Res
        {
            private readonly string _name;
            public Res(string name) { _name = name; }
            public string Name => _name;
            public void Dispose() => Log.Add("drop " + _name);
        }

        """;

    private static async Task<string> RunAsync(string program)
    {
        var built = Keen.Build(Prelude + program);
        var patina = await Keen.PatinaAsync(built);
        Assert.True(patina.IsEmpty, "Patina false positives:\n" + string.Join("\n", patina) + "\n\n" + built.Text);
        return (string)Keen.Run(built, "T", "Run")!;
    }

    [Fact]
    public async Task Owned_Locals_Drop_At_Scope_End_In_Reverse_Order()
        => Assert.Equal("body,drop b,drop a,after", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    {
                        var a = new Res("a");
                        var b = new Res("b");
                        Log.Add("body");
                    }
                    Log.Add("after");
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Several_Declarators_Drop_Separately()
        => Assert.Equal("drop b,drop a", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    {
                        Res a = new Res("a"), b = new Res("b");
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task A_Moved_Value_Is_Dropped_By_Its_New_Owner_Only()
        => Assert.Equal("keep a,drop a,after", await RunAsync("""
            public static class T
            {
                static void Keep(Res r) => Log.Add("keep " + r.Name);

                public static string Run()
                {
                    {
                        var a = new Res("a");
                        Keep(move a);
                        Log.Add("after");
                    }
                    return Log.Flush();
                }
            }
            """));

    [Theory]
    [InlineData(true, "keep a,drop a,end")]
    [InlineData(false, "end,drop a")]
    public async Task A_Conditional_Move_Drops_Only_What_Stayed(bool send, string expected)
    {
        var program = """
            public static class T
            {
                static void Keep(Res r) => Log.Add("keep " + r.Name);

                public static string Run()
                {
                    {
                        var a = new Res("a");
                        if (SEND) Keep(move a);
                        Log.Add("end");
                    }
                    return Log.Flush();
                }
            }
            """.Replace("SEND", send ? "true" : "false");
        Assert.Equal(expected, await RunAsync(program));
    }

    [Fact]
    public async Task An_Exception_Still_Drops()
        => Assert.Equal("drop b,drop a,caught", await RunAsync("""
            public static class T
            {
                static void Fail() => throw new InvalidOperationException("boom");

                public static string Run()
                {
                    try
                    {
                        var a = new Res("a");
                        var b = new Res("b");
                        Fail();
                    }
                    catch (InvalidOperationException)
                    {
                        Log.Add("caught");
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Return_Moves_Implicitly()
        => Assert.Equal("made,got m,drop m", await RunAsync("""
            public static class T
            {
                static Res Make()
                {
                    var r = new Res("m");
                    Log.Add("made");
                    return r;
                }

                static Res Pass(Res r) => r;

                public static string Run()
                {
                    {
                        var m = Pass(Make());
                        Log.Add("got " + m.Name);
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task An_Owned_Parameter_Is_Dropped_When_The_Method_Returns()
        => Assert.Equal("use p,drop p,after", await RunAsync("""
            public static class T
            {
                static void Use(Res r) { Log.Add("use " + r.Name); }

                public static string Run()
                {
                    Use(new Res("p"));
                    Log.Add("after");
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Moves_Inside_A_Loop()
        => Assert.Equal("drop 0,keep 1,drop 1,drop 2", await RunAsync("""
            public static class T
            {
                static void Keep(Res r) => Log.Add("keep " + r.Name);

                public static string Run()
                {
                    for (var i = 0; i < 3; i++)
                    {
                        var r = new Res(i.ToString());
                        if (i == 1)
                        {
                            Keep(move r);
                            continue;
                        }
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Overwriting_An_Owned_Field_Drops_The_Old_Value()
        => Assert.Equal("drop 1,set,drop 2", await RunAsync("""
            public class Holder
            {
                private Res _value;
                public Holder(Res value) => _value = move value;
                public void Set(Res value) => _value = move value;
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var holder = new Holder(new Res("1"));
                        holder.Set(new Res("2"));
                        Log.Add("set");
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Take_Empties_The_Field()
        => Assert.Equal("took t,drop t,drop holder", await RunAsync("""
            public class Holder
            {
                private Res? _value;
                public Holder(Res value) => _value = move value;
                public Res? TakeValue() => take _value;
                public void Dispose() => Log.Add("drop holder");
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var holder = new Holder(new Res("t"));
                        var taken = holder.TakeValue();
                        Log.Add("took " + taken?.Name);
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Fields_Drop_In_Reverse_Declaration_Order_After_A_Hand_Written_Dispose()
        => Assert.Equal("dispose pair,drop second,drop first", await RunAsync("""
            public class Pair
            {
                private Res _first;
                private readonly Res _second;
                public Pair(Res first, Res second)
                {
                    _first = move first;
                    _second = move second;
                }
                public void Dispose() => Log.Add("dispose pair");
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var pair = new Pair(new Res("first"), new Res("second"));
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task A_Derived_Owned_Class_Drops_Its_Fields_Then_The_Base_Fields()
        => Assert.Equal("drop derived,drop base", await RunAsync("""
            public class Base
            {
                private Res _a;
                public Base(Res a) => _a = move a;
            }

            public class Derived : Base
            {
                private Res _b;
                public Derived(Res a, Res b) : base(move a) => _b = move b;
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        var d = new Derived(new Res("base"), new Res("derived"));
                    }
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task Owned_Struct_Locals_And_Fields_Return_Their_Leases()
        => Assert.Equal("in use 2,taken 1,in use 1,in use 0", await RunAsync("""
            public class Buffered
            {
                private Lease<int> _lease;
                public Buffered(in Pool<int> pool) => _lease = pool.New();
                public Lease<int> TakeLease() => take _lease;
            }

            public static class T
            {
                public static string Run()
                {
                    var pool = new Pool<int>(capacity: 4);
                    {
                        var lease = pool.New();
                        var buffered = new Buffered(in pool);
                        Log.Add("in use " + pool.InUse);
                        {
                            var taken = buffered.TakeLease();
                            Log.Add("taken " + (taken.IsAllocated ? 1 : 0));
                        }
                        Log.Add("in use " + pool.InUse);
                    }
                    Log.Add("in use " + pool.InUse);
                    return Log.Flush();
                }
            }
            """));

    [Fact]
    public async Task A_Gc_Block_Runs_Its_Statements_And_Keeps_Its_Declarations_Visible()
        => Assert.Equal("3,drop g", await RunAsync("""
            public static class T
            {
                public static string Run()
                {
                    {
                        gc { var list = new List<int> { 1, 2, 3 }; var g = new Res("g"); }
                        Log.Add(list.Count.ToString());
                    }
                    return Log.Flush();
                }
            }
            """));
}
