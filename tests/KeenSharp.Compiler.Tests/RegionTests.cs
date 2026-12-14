using System;
using System.Linq;
using System.Threading.Tasks;
using KeenSharp.Compiler.Tests.Infrastructure;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// Arena objects and their regions (design.md; docs/milestone2.md, "Arena regions"): an object's region is the scope of
/// the arena variable named in <c>new(arena)</c>, or an arena parameter's caller region, cut short by the arena's
/// <c>Reset()</c>. The compiler marks arena classes <c>[ArenaObject]</c>, ties results from an arena parameter to it
/// (<c>[return: RegionOf]</c>) and infers <c>[Borrowed]</c>/<c>[StoredIn]</c> on parameters; Patina (PAT032, PAT033,
/// PAT035) checks the lowered code, and its diagnostics land on <c>.ks</c> lines.
/// </summary>
public class RegionTests
{
    private const string Prelude = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using KeenSharp;

        class TreeNode
        {
            TreeNode? left, right;

            public TreeNode(TreeNode? left, TreeNode? right)
            {
                this.left = left;
                this.right = right;
            }

            public int ItemCheck() => left is null ? 1 : 1 + left.ItemCheck() + right!.ItemCheck();

            public void SetLeft(TreeNode? node) => left = node;

            public static TreeNode BottomUpTree<TArena>(ref TArena arena, int depth)
                where TArena : struct, IArena
                => depth > 0
                    ? new(arena) TreeNode(BottomUpTree(ref arena, depth - 1), BottomUpTree(ref arena, depth - 1))
                    : new(arena) TreeNode(null, null);
        }

        """;

    /// <summary>The 1-based line of the first line of <paramref name="source"/> containing <paramref name="marker"/>.</summary>
    private static int LineOf(string source, string marker)
    {
        var lines = source.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(marker, StringComparison.Ordinal))
            {
                return i + 1;
            }
        }

        throw new ArgumentException($"'{marker}' is not in the source");
    }

    /// <summary>Builds the program and returns Patina's diagnostics as "PAT032 Test.ks:12: message".</summary>
    private static async Task<(Built Built, string[] Diagnostics)> CheckAsync(string source)
    {
        var built = Keen.Build(source);
        var patina = await Keen.PatinaAsync(built);
        return (built, [.. patina.Select(d =>
        {
            var span = d.Location.GetMappedLineSpan();
            return $"{d.Id} {span.Path}:{span.StartLinePosition.Line + 1}: {d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
        })]);
    }

    [Fact]
    public async Task The_BinaryTrees_Pattern_Is_Clean_And_Annotated()
    {
        var source = Prelude + """
            static class T
            {
                public static int Run(int depth, int workers)
                {
                    int stretch;
                    {
                        var arena = new Arena();
                        stretch = TreeNode.BottomUpTree(ref arena, depth + 1).ItemCheck();
                    }

                    var longLivedArena = new Arena();
                    var longLived = TreeNode.BottomUpTree(ref longLivedArena, depth);
                    var checks = new int[workers];
                    Parallel.For(0, workers, w => checks[w] = Worker(depth) + longLived.ItemCheck());
                    return stretch + checks[0] + Look(longLived);
                }

                static int Worker(int depth)
                {
                    int check = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        var arena = new Arena();
                        check += TreeNode.BottomUpTree(ref arena, depth).ItemCheck();
                    }

                    return check;
                }

                static int Look(TreeNode node) => node.ItemCheck();
            }
            """;
        var (built, diagnostics) = await CheckAsync(source);
        Assert.Empty(diagnostics);
        Assert.Contains("[global::Patina.ArenaObject] class TreeNode", built.Text);
        Assert.Contains("public TreeNode([global::Patina.StoredIn] TreeNode? left, [global::Patina.StoredIn] TreeNode? right)", built.Text);
        Assert.Contains("__KeenNew<__TKeenAlloc>(ref __TKeenAlloc __keenAlloc, [global::Patina.StoredIn(\"__keenAlloc\")] TreeNode? left, [global::Patina.StoredIn(\"__keenAlloc\")] TreeNode? right)", built.Text);
        Assert.Contains("[return: global::Patina.RegionOf(\"arena\")] public static TreeNode BottomUpTree<TArena>(ref TArena arena, int depth)", built.Text);
        Assert.Contains("static int Look([global::Patina.Borrowed] TreeNode node)", built.Text);
        Assert.Contains("public void SetLeft([global::Patina.StoredIn] TreeNode? node)", built.Text);
    }

    [Fact]
    public async Task An_Inner_Region_May_Point_To_An_Outer_One_Not_The_Reverse()
    {
        var source = Prelude + """
            static class T
            {
                public static int Run()
                {
                    var outer = new Arena();                         // outer
                    var root = new(outer) TreeNode(null, null);
                    {
                        var inner = new Arena();                     // inner
                        var child = new(inner) TreeNode(root, root); // fine: inner points to outer
                        child.SetLeft(root);
                        root.SetLeft(child);                         // error: outer points to inner
                    }

                    return root.ItemCheck();
                }
            }
            """;
        var (_, diagnostics) = await CheckAsync(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(
            $"PAT032 Test.ks:{LineOf(source, "error: outer points to inner")}: 'child' belongs to the arena 'inner' declared on line {LineOf(source, "// inner")} and can't be passed to 'node' of 'TreeNode.SetLeft', which keeps it in an object from the arena 'outer' declared on line {LineOf(source, "// outer")}, which may outlive it",
            diagnostic);
    }

    /// <summary>A hand-written <c>Reset()</c> ends the region early for what was allocated before it (PAT035).</summary>
    [Fact]
    public async Task An_Arena_Object_Used_After_A_Hand_Written_Reset_Is_An_Error()
    {
        var source = Prelude + """
            static class T
            {
                public static int Run()
                {
                    var arena = new Arena();                         // arena
                    var tree = TreeNode.BottomUpTree(ref arena, 2);
                    var before = tree.ItemCheck();
                    arena.Reset();                                   // reset
                    return before + tree.ItemCheck();                // stale
                }

                public static int Fine()
                {
                    var arena = new Arena();
                    var total = 0;
                    for (var i = 0; i < 3; i++)
                    {
                        var tree = TreeNode.BottomUpTree(ref arena, 2);
                        total += tree.ItemCheck();
                        arena.Reset();
                    }

                    var again = TreeNode.BottomUpTree(ref arena, 1);
                    return total + again.ItemCheck();
                }
            }
            """;
        var (_, diagnostics) = await CheckAsync(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(
            $"PAT035 Test.ks:{LineOf(source, "// stale")}: 'tree' belongs to the arena 'arena' declared on line {LineOf(source, "// arena")} and is used after 'arena.Reset()' on line {LineOf(source, "// reset")} freed it. Use it before the reset, or allocate it again after",
            diagnostic);
    }

    /// <summary>
    /// An object from an arena parameter lives in the caller's region: a parameter kept in it must outlive the caller's
    /// arena (<c>[StoredIn(nameof(arena))]</c>), which Patina checks where the method is called.
    /// </summary>
    [Fact]
    public async Task An_Object_From_An_Arena_Parameter_Belongs_To_The_Callers_Arena()
    {
        var source = Prelude + """
            static class T
            {
                static TreeNode Graft<TArena>(ref TArena arena, TreeNode child)
                    where TArena : struct, IArena
                    => new(arena) TreeNode(child, null);

                public static int Run()
                {
                    var outer = new Arena();                         // outer
                    var root = new(outer) TreeNode(null, null);
                    {
                        var inner = new Arena();                     // inner
                        var child = new(inner) TreeNode(null, null);
                        var fine = Graft(ref inner, root);           // fine: an inner object points to an outer one
                        var bad = Graft(ref outer, child);           // error
                        return fine.ItemCheck() + bad.ItemCheck();
                    }
                }
            }
            """;
        var (built, diagnostics) = await CheckAsync(source);
        Assert.Contains("static TreeNode Graft<TArena>(ref TArena arena, [global::Patina.StoredIn(\"arena\")] TreeNode child)", built.Text);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(
            $"PAT032 Test.ks:{LineOf(source, "// error")}: 'child' belongs to the arena 'inner' declared on line {LineOf(source, "// inner")} and can't be passed to 'child' of 'T.Graft', which keeps it in an object from the arena 'outer' declared on line {LineOf(source, "// outer")}, which may outlive it",
            diagnostic);
    }

    [Fact]
    public async Task A_Task_Can_Not_Capture_An_Arena_Object_But_Parallel_For_Can()
    {
        var source = Prelude + """
            static class T
            {
                public static int Run()
                {
                    var arena = new Arena();                               // arena
                    var tree = TreeNode.BottomUpTree(ref arena, 3);
                    var total = 0;
                    Parallel.For(0, 2, i => total += tree.ItemCheck());   // fine
                    var task = Task.Run(() => tree.ItemCheck());          // task
                    return total + task.Result;
                }

                public static int Own() => Task.Run(() =>
                {
                    var own = new Arena();                                 // the task's own arena
                    return TreeNode.BottomUpTree(ref own, 3).ItemCheck();
                }).Result;
            }
            """;
        var (_, diagnostics) = await CheckAsync(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.StartsWith($"PAT032 Test.ks:{LineOf(source, "// task")}: 'tree' belongs to the arena 'arena' declared on line {LineOf(source, "// arena")} and can't be captured by a task that outlives it. Give the task its own arena, or copy what it needs to the heap", diagnostic);
    }

    [Fact]
    public async Task A_Method_That_Keeps_Its_Parameter_Is_Reported_Where_An_Arena_Object_Is_Passed()
    {
        var source = Prelude + """
            static class T
            {
                static TreeNode? s_last;

                static void Keep(TreeNode node) => s_last = node;   // fine on its own: callers can't pass arena objects

                static int Look(TreeNode node) => node.ItemCheck();

                public static int Run()
                {
                    Keep(new TreeNode(null, null));                  // fine: a heap object
                    var arena = new Arena();                         // arena
                    var tree = TreeNode.BottomUpTree(ref arena, 2);
                    Keep(tree);                                      // error
                    return Look(tree);
                }
            }
            """;
        var (built, diagnostics) = await CheckAsync(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.StartsWith($"PAT032 Test.ks:{LineOf(source, "// error")}: 'tree' belongs to the arena 'arena' declared on line {LineOf(source, "// arena")} and can't be passed to 'node' of 'T.Keep', which may keep it. Copy it to the heap, or mark 'node' [Borrowed]", diagnostic);
        Assert.Contains("static void Keep(TreeNode node)", built.Text);
        Assert.Contains("static int Look([global::Patina.Borrowed] TreeNode node)", built.Text);
    }

    [Fact]
    public async Task Stores_And_Returns_That_Outlive_The_Arena()
    {
        var source = Prelude + """
            class Holder
            {
                public TreeNode? Node;
            }

            static class T
            {
                static TreeNode? s_last;

                static TreeNode Leak()
                {
                    var arena = new Arena();
                    return TreeNode.BottomUpTree(ref arena, 2);      // returned
                }

                public static int Run(Holder holder)
                {
                    var arena = new Arena();
                    var tree = TreeNode.BottomUpTree(ref arena, 2);
                    s_last = tree;                                   // static
                    holder.Node = tree;                              // heap object
                    return tree.ItemCheck();
                }
            }
            """;
        var (_, diagnostics) = await CheckAsync(source);
        Assert.Equal(3, diagnostics.Length);
        Assert.Contains(diagnostics, d => d.StartsWith($"PAT032 Test.ks:{LineOf(source, "// returned")}: This TreeNode belongs to the arena 'arena' declared on line {LineOf(source, "// returned") - 1} and can't be returned from 'Leak', which outlives it", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.StartsWith($"PAT032 Test.ks:{LineOf(source, "// static")}: 'tree' belongs to the arena 'arena' declared on line", StringComparison.Ordinal) && d.EndsWith("can't be stored in static 's_last', which outlives it", StringComparison.Ordinal));
        Assert.Contains(diagnostics, d => d.StartsWith($"PAT032 Test.ks:{LineOf(source, "// heap object")}: 'tree' belongs to the arena 'arena' declared on line", StringComparison.Ordinal) && d.EndsWith("can't be stored in 'holder.Node', which may outlive it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_Class_Scoped_Arena_Lives_As_Long_As_Its_Instance()
    {
        var source = Prelude + """
            class Cache
            {
                Arena arena = new();
                TreeNode? last;

                public int Add() { last = new(arena) TreeNode(null, last); return last.ItemCheck(); }   // fine

                public TreeNode Last() => last!;                                                   // returned
            }
            """;
        var (_, diagnostics) = await CheckAsync(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal($"PAT032 Test.ks:{LineOf(source, "// returned")}: 'last' belongs to the arena of this Cache and can't be returned from 'Last', which outlives it", diagnostic);
    }

    [Fact]
    public async Task An_Async_Method_Can_Not_Use_A_Borrowed_Arena_Object_After_An_Await()
    {
        var source = Prelude + """
            static class T
            {
                static async Task<int> Count(TreeNode node)
                {
                    var before = node.ItemCheck();
                    await Task.Yield();                                  // await
                    return before + node.ItemCheck();                    // after
                }

                static async Task<int> Own()
                {
                    var arena = new Arena();
                    var tree = TreeNode.BottomUpTree(ref arena, 2);
                    await Task.Yield();
                    return tree.ItemCheck();                             // fine: the method's own arena
                }
            }
            """;
        var (built, diagnostics) = await CheckAsync(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.StartsWith($"PAT033 Test.ks:{LineOf(source, "// after")}: 'node' belongs to the caller's arena and is used after the 'await' on line {LineOf(source, "// await")}", diagnostic);
        Assert.Contains("static async Task<int> Count([global::Patina.Borrowed] TreeNode node)", built.Text);
    }

    [Fact]
    public async Task Plain_New_Copies_Out_Of_The_Arena()
    {
        var source = Prelude + """
            static class T
            {
                static TreeNode? s_last;
                static int[]? s_counts;

                public static int Run()
                {
                    var pool = new Pool<int>(capacity: 4, slotLength: 8);
                    var arena = new Arena();
                    var tree = TreeNode.BottomUpTree(ref arena, 2);
                    s_last = new TreeNode(null, null);                   // fine: a GC object
                    var counts = new int[3];                             // a GC array, not the pool's
                    counts[0] = tree.ItemCheck() + pool.InUse;
                    return s_last.ItemCheck() + counts[0];
                }
            }
            """;
        var (built, diagnostics) = await CheckAsync(source);
        Assert.Empty(diagnostics);
        Assert.Contains("s_last = new TreeNode(null, null);", built.Text);
        Assert.Contains("var counts = global::KeenSharp.OwnedArray<int>.New(3);", built.Text);
        Assert.Equal(8, (int)Keen.Run(built, "T", "Run")!);
    }

    [Fact]
    public async Task Native_Handles_Follow_The_Same_Rules()
    {
        var source = """
            using System;
            using KeenSharp.Native;

            class Node
            {
                Node? next;

                public Node(Node? next) { this.next = next; }

                public void Link(Node? node) => next = node;

                public int Count() => next is null ? 1 : 1 + next.Count();
            }

            static class T
            {
                public static int Run()
                {
                    var outer = new NativeArena();                   // outer
                    var root = new(outer) Node(null);
                    {
                        var inner = new NativeArena();               // inner
                        var child = new(inner) Node(root);           // fine
                        root.Link(child);                            // error
                    }

                    return root.Count();
                }
            }
            """;
        var (built, diagnostics) = await CheckAsync(source);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(
            $"PAT032 Test.ks:{LineOf(source, "// error")}: 'child' belongs to the arena 'inner' declared on line {LineOf(source, "// inner")} and can't be passed to 'node' of 'Node.Link', which keeps it in an object from the arena 'outer' declared on line {LineOf(source, "// outer")}, which may outlive it",
            diagnostic);
        Assert.Contains("[global::Patina.ArenaObject] unsafe struct Node", built.Text);
    }

    [Fact]
    public void Parameters_Kept_In_Another_Parameter_Or_Passed_On_Are_Inferred()
    {
        var text = Keen.LowerText(Prelude + """
            static class T
            {
                static TreeNode? s_last;

                static void Attach(TreeNode child, TreeNode parent) => parent.SetLeft(child);

                static int Twice(TreeNode node) => Once(node) + Once(node);

                static int Once(TreeNode node) => node.ItemCheck();

                static void Escape(TreeNode node) => Keep(node);

                static void Keep(TreeNode node) => s_last = node;

                static void Each(List<TreeNode> nodes, Action<TreeNode> action) => nodes.ForEach(action);

                static void Later(Action action) => Task.Run(action);
            }
            """);
        Assert.Contains("static void Attach([global::Patina.StoredIn(\"parent\")] TreeNode child, [global::Patina.Borrowed] TreeNode parent)", text);
        Assert.Contains("static int Twice([global::Patina.Borrowed] TreeNode node)", text);
        Assert.Contains("static void Escape(TreeNode node)", text);
        Assert.Contains("static void Keep(TreeNode node)", text);
        Assert.Contains("static void Each(List<TreeNode> nodes, [global::Patina.Borrowed] Action<TreeNode> action)", text);
        Assert.Contains("static void Later(Action action)", text);
    }

    [Fact]
    public async Task Arena_Objects_Are_Shared_Freely_And_Move_Is_Allowed_But_Not_Required()
    {
        var source = Prelude + """
            static class T
            {
                static int Look(TreeNode node) => node.ItemCheck();

                public static int Run()
                {
                    var arena = new Arena();
                    var a = TreeNode.BottomUpTree(ref arena, 2);
                    var b = a;                                       // a copy: both share the object
                    var c = move a;                                  // allowed, not required
                    var total = Look(move b) + Look(c);
                    var parent = new(arena) TreeNode(c, c);          // the same child twice: no double drop
                    return total + a.ItemCheck() + b.ItemCheck() + parent.ItemCheck();   // no use-after-move
                }
            }
            """;
        var (built, diagnostics) = await CheckAsync(source);
        Assert.Empty(diagnostics);
        Assert.Empty(Keen.Lower(source).Diagnostics);
        Assert.Equal(7 * 4 + 15, (int)Keen.Run(built, "T", "Run")!);
    }
}
