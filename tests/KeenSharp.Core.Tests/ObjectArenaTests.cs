using System;
using System.Collections.Generic;

namespace KeenSharp.Core.Tests;

public class ObjectArenaTests
{
    private sealed class Node
    {
        public Node? Left;
        public Node? Right;
        public int Value;
    }

    [Fact]
    public void New_Hands_Out_Distinct_Objects_And_Grows()
    {
        using var arena = new ObjectArena<Node>(capacity: 2);
        var seen = new HashSet<Node>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < 100; i++)
        {
            Assert.True(seen.Add(arena.New()));
        }

        Assert.Equal(100, arena.Count);
        Assert.Equal(100, arena.Created);
    }

    [Fact]
    public void Reset_Recycles_The_Same_Objects_In_Order()
    {
        using var arena = new ObjectArena<Node>();
        var first = new Node[10];
        for (var i = 0; i < first.Length; i++)
        {
            first[i] = arena.New();
            first[i].Value = i;
        }

        arena.Reset();
        Assert.Equal(0, arena.Count);
        Assert.Equal(10, arena.Created);

        for (var i = 0; i < first.Length; i++)
        {
            var again = arena.New();
            Assert.Same(first[i], again);
            Assert.Equal(i, again.Value);   // as its last user left it: the caller sets every field
        }

        // One past what it held: a new object.
        Assert.DoesNotContain(arena.New(), first);
        Assert.Equal(11, arena.Created);
    }

    [Fact]
    public void Build_And_Reset_Cycles_Allocate_Nothing_After_Warmup()
    {
        var arena = new ObjectArena<Node>();
        try
        {
            static Node Build(ref ObjectArena<Node> arena, int depth)
            {
                var node = arena.New();
                node.Left = depth > 0 ? Build(ref arena, depth - 1) : null;
                node.Right = depth > 0 ? Build(ref arena, depth - 1) : null;
                return node;
            }

            static int Check(Node node) => node.Left is null ? 1 : 1 + Check(node.Left) + Check(node.Right!);

            // Warm up: the first build creates the objects (and JITs the code).
            Assert.Equal(1023, Check(Build(ref arena, 9)));
            arena.Reset();
            Assert.Equal(1023, Check(Build(ref arena, 9)));
            arena.Reset();

            // No asserts inside the measured loop: xunit's Assert.Equal allocates a comparer per call.
            var total = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 20; i++)
            {
                total += Check(Build(ref arena, 9));
                arena.Reset();
            }

            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0, allocated);
            Assert.Equal(20 * 1023, total);
            Assert.Equal(1023, arena.Created);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Disposed_Or_Default_Arena_Throws_And_Dispose_Is_Idempotent()
    {
        var arena = new ObjectArena<Node>();
        Assert.True(arena.IsAllocated);
        arena.New();
        var copy = arena;
        arena.Dispose();
        arena.Dispose();

        Assert.False(arena.IsAllocated);
        Assert.Equal(0, arena.Count);
        Assert.Throws<ObjectDisposedException>(() => arena.New());
        Assert.Throws<ObjectDisposedException>(() => arena.Reset());

        // A copy shares the state, so it sees the dispose too.
        Assert.False(copy.IsAllocated);
        Assert.Throws<ObjectDisposedException>(() => copy.New());
        copy.Dispose();

        var none = default(ObjectArena<Node>);
        Assert.False(none.IsAllocated);
        Assert.Throws<ObjectDisposedException>(() => none.New());
        none.Dispose();
    }

    [Fact]
    public void Capacity_Must_Be_Positive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObjectArena<Node>(0));
    }
}
