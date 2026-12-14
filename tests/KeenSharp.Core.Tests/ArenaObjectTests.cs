using System;

namespace KeenSharp.Core.Tests;

/// <summary>
/// <see cref="Arena.NewObject{T}"/>: the managed arena serving classes, the lowering target of <c>new C(...)</c> for an
/// owned <c>.ks</c> class with <c>using new Arena()</c> in scope.
/// </summary>
public class ArenaObjectTests
{
    private sealed class Node : IArenaObject<Node>
    {
        public static int Created;

        public Node? Left;
        public Node? Right;

        private Node()
        {
        }

        public static Node CreateForArena()
        {
            Created++;
            return new Node();
        }

        public Node Init(Node? left, Node? right)
        {
            Left = left;
            Right = right;
            return this;
        }
    }

    private sealed class Leaf : IArenaObject<Leaf>
    {
        public int Value;

        public static Leaf CreateForArena() => new();
    }

    [Fact]
    public void NewObject_Hands_Out_Distinct_Objects_And_Reset_Reuses_Them_In_Order()
    {
        using var arena = new Arena();
        var first = new Node[100];
        for (var i = 0; i < first.Length; i++)
        {
            first[i] = arena.NewObject<Node>();
        }

        Assert.Equal(first.Length, new System.Collections.Generic.HashSet<Node>(first).Count);
        arena.Reset();
        for (var i = 0; i < first.Length; i++)
        {
            Assert.Same(first[i], arena.NewObject<Node>());
        }

        Assert.DoesNotContain(arena.NewObject<Node>(), first);
    }

    [Fact]
    public void Each_Class_Has_Its_Own_List_And_Values_Share_The_Arena()
    {
        using var arena = new Arena(chunkSize: 64);
        var node = arena.NewObject<Node>();
        var leaf = arena.NewObject<Leaf>();
        ref var number = ref arena.New<long>();
        number = 7;
        leaf.Value = 3;
        arena.Reset();
        Assert.Same(leaf, arena.NewObject<Leaf>());
        Assert.Same(node, arena.NewObject<Node>());
        Assert.Equal(0, arena.New<long>());
    }

    [Fact]
    public void Arenas_Do_Not_Share_Objects()
    {
        using var a = new Arena();
        using var b = new Arena();
        Assert.NotSame(a.NewObject<Leaf>(), b.NewObject<Leaf>());
    }

    [Fact]
    public void Build_And_Reset_Cycles_Allocate_Nothing_After_Warmup()
    {
        var arena = new Arena();
        try
        {
            static Node Build(ref Arena arena, int depth)
                => depth > 0
                    ? arena.NewObject<Node>().Init(Build(ref arena, depth - 1), Build(ref arena, depth - 1))
                    : arena.NewObject<Node>().Init(null, null);

            static int Check(Node node) => node.Left is null ? 1 : 1 + Check(node.Left) + Check(node.Right!);

            var created = Node.Created;
            Assert.Equal(1023, Check(Build(ref arena, 9)));
            arena.Reset();
            Assert.Equal(1023, Check(Build(ref arena, 9)));
            arena.Reset();

            var total = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 20; i++)
            {
                total += Check(Build(ref arena, 9));
                arena.Reset();
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(20 * 1023, total);
            Assert.Equal(1023, Node.Created - created);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Generic_Callers_Allocate_Through_IObjectAllocator()
    {
        static Leaf Make<TAlloc>(ref TAlloc alloc, int value)
            where TAlloc : struct, IObjectAllocator
        {
            var leaf = alloc.NewObject<Leaf>();
            leaf.Value = value;
            return leaf;
        }

        using var arena = new Arena();
        var arenaCopy = arena;
        Assert.Equal(5, Make(ref arenaCopy, 5).Value);
    }

    [Fact]
    public void Disposed_Or_Default_Arena_Throws()
    {
        var arena = new Arena();
        arena.NewObject<Leaf>();
        arena.Dispose();
        Assert.Throws<ObjectDisposedException>(() => arena.NewObject<Leaf>());
        Assert.Throws<ObjectDisposedException>(() => default(Arena).NewObject<Leaf>());
    }
}
