using System.Linq;
using System.Threading.Tasks;
using KeenSharp.Compiler.Tests.Infrastructure;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// Phase 3 (docs/milestone2.md): owned classes allocated from a scope allocator. Each program is lowered, compiled,
/// checked by Patina strict (which must report nothing), then run.
/// </summary>
public class Phase3LoweringTests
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

        """;

    private const string TreeNode = """
        class TreeNode
        {
            TreeNode? left, right;

            public TreeNode(TreeNode? left, TreeNode? right)
            {
                this.left = left;
                this.right = right;
            }

            public int ItemCheck() => left is null ? 1 : 1 + left.ItemCheck() + right!.ItemCheck();

            public static TreeNode BottomUpTree(int depth) uses allocator
                => depth > 0
                    ? new TreeNode(BottomUpTree(depth - 1), BottomUpTree(depth - 1))
                    : new TreeNode(null, null);
        }

        """;

    internal static async Task<(Built Built, string Result)> RunAsync(string program, params string[] csharp)
    {
        var built = Keen.Build(Prelude + program, csharp);
        var patina = await Keen.PatinaAsync(built);
        Assert.True(patina.IsEmpty, "Patina false positives:\n" + string.Join("\n", patina) + "\n\n" + built.Text);
        return (built, (string)Keen.Run(built, "T", "Run")!);
    }

    [Fact]
    public async Task A_Tree_From_A_Block_Arena_Is_Built_And_Checked()
    {
        var (built, result) = await RunAsync(TreeNode + """
            public static class T
            {
                public static string Run()
                {
                    int check;
                    {
                        using new Arena();
                        check = TreeNode.BottomUpTree(6).ItemCheck();
                    }
                    return check.ToString();
                }
            }
            """);
        Assert.Equal("127", result);
        Assert.Contains("TreeNode.__KeenNew(ref __keenAlloc,", built.Text);
        Assert.Contains("BottomUpTree(ref __keenAlloc0, 6)", built.Text);
    }

    [Fact]
    public async Task The_Arena_In_A_Loop_Body_Is_Hoisted_And_Reset_On_Every_Path()
    {
        // The same two objects every iteration, 'continue' included: one arena, reset at the end of each iteration.
        var (built, result) = await RunAsync("""
            class Node
            {
                public int Value;
                public Node(int value) { Value = value; }
            }

            public static class T
            {
                public static string Run()
                {
                    var seen = new HashSet<object>();
                    int total = 0;
                    for (int i = 0; i < 10; i++)
                    {
                        using new Arena();
                        var a = new Node(i);
                        var b = new Node(2 * i);
                        seen.Add(a);
                        seen.Add(b);
                        if (i % 3 == 0)
                        {
                            continue;
                        }

                        total += a.Value + b.Value;
                    }

                    return total + ":" + seen.Count;
                }
            }
            """);
        Assert.Equal("81:2", result);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(built.Text, @"new Arena\(\)"));
        Assert.Contains("__keenAlloc0.Reset();", built.Text);
        Assert.True(built.Text.IndexOf("var __keenAlloc0 = new Arena();", System.StringComparison.Ordinal) < built.Text.IndexOf("for (int i", System.StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nested_Loops_Hoist_To_The_Outermost_Loop_The_Initializer_Allows()
    {
        var (built, result) = await RunAsync(TreeNode + """
            public static class T
            {
                public static string Run()
                {
                    var checks = new List<int>();
                    for (int depth = 2; depth <= 6; depth += 2)
                    {
                        int check = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            using new Arena();
                            check += TreeNode.BottomUpTree(depth).ItemCheck();
                        }

                        for (int i = 0; i < 2; i++)
                        {
                            using new Arena(64 * depth);
                            check += TreeNode.BottomUpTree(depth).ItemCheck();
                        }

                        checks.Add(check);
                    }

                    return string.Join(" ", checks);
                }
            }
            """);
        Assert.Equal("42 186 762", result);

        // The first arena moves out of both loops; the second depends on 'depth', so only out of its own.
        var text = built.Text;
        Assert.True(text.IndexOf("var __keenAlloc0 = new Arena();", System.StringComparison.Ordinal) < text.IndexOf("for (int depth", System.StringComparison.Ordinal));
        var second = text.IndexOf("var __keenAlloc1 = new Arena(64 * depth);", System.StringComparison.Ordinal);
        Assert.True(second > text.IndexOf("for (int depth", System.StringComparison.Ordinal));
        Assert.True(second < text.LastIndexOf("for (int i", System.StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Reused_Object_Is_Reset_Like_A_New_One()
    {
        // B has an initializer, L none: both go back to them on a reused object. A is set first by the constructor.
        var (built, result) = await RunAsync("""
            class Node
            {
                public int A;
                public int B = 5;
                public List<int>? L;
                public readonly string Name;

                public Node(int a)
                {
                    A = a;
                    Name = "n" + a;
                }

                public void Mutate()
                {
                    B = 99;
                    L = new List<int>();
                }
            }

            public static class T
            {
                public static string Run()
                {
                    for (int i = 0; i < 3; i++)
                    {
                        using new Arena();
                        var n = new Node(i);
                        Log.Add($"{n.A},{n.B},{n.L is null},{n.Name}");
                        n.Mutate();
                    }

                    return Log.Flush();
                }
            }
            """);
        Assert.Equal("0,5,True,n0,1,5,True,n1,2,5,True,n2", result);
        Assert.DoesNotContain("this.A = default!;", built.Text.Substring(built.Text.IndexOf("__KeenInit(int a)", System.StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Chained_Constructors_And_Early_Returns_Run_On_Arena_Objects()
    {
        var (_, result) = await RunAsync("""
            class P
            {
                public int X, Y;

                public P(int x) : this(x, 7)
                {
                    X += 100;
                }

                public P(int x, int y)
                {
                    X = x;
                    if (y < 0)
                    {
                        return;
                    }

                    Y = y;
                }
            }

            public static class T
            {
                public static string Run()
                {
                    using new Arena();
                    var a = new P(1);
                    var b = new P(2, -1);
                    var c = new P(3, 4);
                    return $"{a.X},{a.Y} {b.X},{b.Y} {c.X},{c.Y}";
                }
            }
            """);
        Assert.Equal("101,7 2,0 3,4", result);
    }

    [Fact]
    public async Task Class_Allocators_Named_Allocators_And_The_Heap_Serve_The_Same_Class()
    {
        var (built, result) = await RunAsync("""
            class Node
            {
                public int Value;
                public Node(int value) { Value = value; }
            }

            class Factory
            {
                using new Arena();

                // An object from the class's arena lives as long as the factory: it can't be returned (PAT032).
                public int Make(int value) => new Node(value).Value;
            }

            public static class T
            {
                public static string Run()
                {
                    var factory = new Factory();
                    var fromClass = factory.Make(1);
                    var heap = new Node(2);
                    using Arena scratch = new();
                    var named = new Node(3);
                    var explicitly = new(scratch) Node(4);
                    return $"{fromClass} {heap.Value} {named.Value} {explicitly.Value}";
                }
            }
            """);
        Assert.Equal("1 2 3 4", result);
        Assert.Contains("global::Node.__KeenNew(ref this.__keenAlloc0, value)", built.Text);
        Assert.Contains("var heap = new Node(2);", built.Text);
        Assert.Contains("global::Node.__KeenNew(ref scratch, 3)", built.Text);
        Assert.Contains("global::Node.__KeenNew(ref scratch, 4)", built.Text);
    }

    [Fact]
    public async Task Uses_Allocator_Works_On_Local_Functions_Generic_Methods_And_Instance_Methods()
    {
        var (built, result) = await RunAsync("""
            class Node
            {
                public int Value;
                public Node? Next;
                public Node(int value, Node? next) { Value = value; Next = next; }
            }

            class Lists
            {
                public Node Chain(int n) uses allocator => n == 0 ? new Node(0, null) : new Node(n, Chain(n - 1));

                public static Node Wrap<TValue>(TValue value) uses allocator => new Node(value!.GetHashCode(), null);
            }

            public static class T
            {
                public static string Run()
                {
                    using new Arena();
                    var lists = new Lists();
                    var chain = lists.Chain(3);
                    var wrapped = Lists.Wrap<int>(42);
                    var local = Make(5);
                    int sum = 0;
                    for (var n = chain; n is not null; n = n.Next)
                    {
                        sum += n.Value;
                    }

                    return $"{sum} {wrapped.Value} {local.Value}";

                    static Node Make(int value) uses allocator => new Node(value, null);
                }
            }
            """);
        Assert.Equal("6 42 5", result);
        Assert.Contains("Lists.Wrap<int, global::KeenSharp.Arena>(ref __keenAlloc0, 42)", built.Text);
    }

    [Fact]
    public void A_Uses_Allocator_Call_With_No_Allocator_Is_KEEN009()
    {
        var result = Keen.Lower(Prelude + TreeNode + """
            public static class T
            {
                public static int Run() => TreeNode.BottomUpTree(3).ItemCheck();
            }
            """);
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("KEEN009", error.Id);
        Assert.Contains("'BottomUpTree' uses its caller's allocator", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_Class_Whose_Drop_Does_Something_Is_KEEN010_From_An_Explicit_Arena()
    {
        var result = Keen.Lower(Prelude + """
            class Holder
            {
                System.IO.MemoryStream stream;
                public Holder() { stream = new System.IO.MemoryStream(); }
            }

            class Outer
            {
                Holder? holder;
                public Outer(Holder? holder) { this.holder = move holder; }
            }

            public static class T
            {
                public static void Run()
                {
                    using Arena scratch = new();
                    var outer = new(scratch) Outer(null);
                }
            }
            """);
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("KEEN010", error.Id);
        Assert.Contains("'Outer' can't come from an arena: it owns a 'Holder', and 'Holder' owns 'stream'", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The native backing: an owned class from a NativeArena is a struct in native memory, handled by pointer
    // -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Tree_From_A_NativeArena_Is_A_Struct_Behind_Pointers()
    {
        var (built, result) = await RunAsync(TreeNode.Replace("class TreeNode", "class TreeNode") + """
            public static class T
            {
                public static string Run()
                {
                    var checks = new List<int>();
                    {
                        using new KeenSharp.Native.NativeArena();
                        checks.Add(TreeNode.BottomUpTree(6).ItemCheck());
                    }

                    for (int depth = 2; depth <= 6; depth += 2)
                    {
                        int check = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            using new KeenSharp.Native.NativeArena();
                            check += TreeNode.BottomUpTree(depth).ItemCheck();
                        }

                        checks.Add(check);
                    }

                    return string.Join(" ", checks);
                }
            }
            """);
        Assert.Equal("127 28 124 508", result);
        var text = built.Text;
        Assert.Contains("unsafe struct TreeNode", text);
        Assert.Contains("TreeNode* left, right;", text);
        Assert.Contains("public static TreeNode* BottomUpTree<__TKeenAlloc>(ref __TKeenAlloc __keenAlloc, int depth) where __TKeenAlloc : struct, global::KeenSharp.Native.IAllocator", text);
        Assert.Contains("left == null ? 1 : 1 + left->ItemCheck() + right->ItemCheck()", text);
        Assert.Contains("global::KeenSharp.Native.Allocator.New<global::TreeNode, __TKeenAlloc>(ref __keenAlloc)", text);
        Assert.Contains("__keenAlloc1.Reset();", text);
    }

    [Fact]
    public async Task Native_Handles_Work_Through_Fields_Locals_This_And_Initializers()
    {
        var (built, result) = await RunAsync("""
            class Node
            {
                public int Value = 10;
                public Node? Next;
                public Node? Self;

                public Node(int value, Node? next)
                {
                    Value += value;
                    Next = next;
                    Self = this;
                }

                public Node(int value) : this(value, null)
                {
                }

                public int Sum() => Next is not null ? Value + Next.Sum() : Value;

                public bool PointsAtItself => Self == this;
            }

            public static class T
            {
                public static string Run()
                {
                    using KeenSharp.Native.NativeArena arena = new();
                    Node last = new Node(1);
                    Node? first = new Node(2, last);
                    var other = new(arena) Node(3, first);
                    return $"{other.Sum()} {first!.Next!.Value} {last.PointsAtItself} {other.Next == first}";
                }
            }
            """);
        Assert.Equal("36 11 True True", result);
        Assert.Contains("Self = ((global::Node*)global::System.Runtime.CompilerServices.Unsafe.AsPointer(ref this));", built.Text);
    }

    [Fact]
    public void A_Native_Class_Needs_A_NativeArena_For_Every_New()
    {
        var result = Keen.Lower(Prelude + """
            class Node
            {
                public int Value;
                public Node(int value) { Value = value; }
            }

            public static class T
            {
                public static int Run()
                {
                    using new KeenSharp.Native.NativeArena();
                    var a = new Node(1);
                    var b = MakeOnHeap();
                    return a.Value + b.Value;
                }

                static Node MakeOnHeap() => new Node(2);
            }
            """);
        var error = Assert.Single(result.Diagnostics);
        Assert.Equal("KEEN010", error.Id);
        Assert.Contains("'Node' is a struct in native memory", error.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void A_Class_From_Both_Backings_Or_With_Managed_Fields_Is_Not_Native()
    {
        var result = Keen.Lower(Prelude + """
            class Named
            {
                public string Name;
                public Named(string name) { Name = name; }
            }

            class Both
            {
                public int Value;
            }

            public static class T
            {
                public static void Run()
                {
                    using KeenSharp.Native.NativeArena native = new();
                    using Arena managed = new();
                    var a = new(native) Named("a");
                    var b = new(native) Both();
                    var c = new(managed) Both();
                }
            }
            """);
        var messages = result.Diagnostics.Select(d => d.Id + ": " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Contains(messages, m => m.StartsWith("KEEN010", System.StringComparison.Ordinal) && m.Contains("'Named' has the field 'Name' of a managed type", System.StringComparison.Ordinal));
        Assert.Contains(messages, m => m.StartsWith("KEEN010", System.StringComparison.Ordinal) && m.Contains("'Both' is allocated from both an Arena and a NativeArena", System.StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Class_Whose_Drop_Does_Something_Comes_From_The_Heap_In_An_Arena_Scope()
    {
        var (built, result) = await RunAsync("""
            class Res
            {
                public void Dispose() => Log.Add("drop");
            }

            class Node
            {
                public int Value;
                public Node(int value) { Value = value; }
            }

            public static class T
            {
                public static string Run()
                {
                    {
                        using new Arena();
                        var node = new Node(1);
                        var res = new Res();
                    }

                    return Log.Flush();
                }
            }
            """);
        Assert.Equal("drop", result);
        Assert.Contains("class Res : global::System.IDisposable", built.Text);
        Assert.Contains("class Node : global::KeenSharp.IArenaObject<global::Node>", built.Text);
    }
}
