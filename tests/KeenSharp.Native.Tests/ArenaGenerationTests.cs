namespace KeenSharp.Native.Tests;

/// <summary>Native classes' debug check: a header word before each struct holds its arena's generation.</summary>
public unsafe class ArenaGenerationTests
{
    private struct Node
    {
        public long Value;
        public int Count;
    }

    [Fact]
    public void The_Header_Holds_The_Arena_Generation_Until_A_Reset()
    {
        var arena = new NativeArena();
        try
        {
            var node = Allocator.NewWithGeneration<Node, NativeArena>(ref arena);
            Assert.Equal(0, (nint)node % sizeof(long));
            Assert.Equal(0L, node->Value);
            Assert.Equal(arena.Generation, Allocator.GenerationOf(node));
            Allocator.GenerationOf(node).ThrowIfStale("Node");

            node->Value = 42;
            node->Count = 7;
            var second = Allocator.NewWithGeneration<Node, NativeArena>(ref arena);
            Assert.Equal(42L, node->Value);   // the header doesn't overlap the previous struct
            Assert.Equal(7, node->Count);
            Assert.True(Allocator.GenerationOf(second).IsCurrent);

            var before = Allocator.GenerationOf(node);
            arena.Reset();
            Assert.False(before.IsCurrent);
            Assert.Throws<StaleArenaObjectException>(() => before.ThrowIfStale("Node"));
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Another_Allocator_Writes_The_Default_Generation()
    {
        var heap = new NativeHeap();
        var node = Allocator.NewWithGeneration<Node, NativeHeap>(ref heap);
        try
        {
            Assert.Equal(default, Allocator.GenerationOf(node));
            Assert.True(Allocator.GenerationOf(node).IsCurrent);
        }
        finally
        {
            heap.Free((ArenaGeneration*)node - 1);
        }
    }

    [Fact]
    public void Disposing_The_Arena_Moves_Its_Generation_On()
    {
        var arena = new NativeArena();
        var generation = arena.Generation;
        arena.Dispose();
        Assert.False(generation.IsCurrent);
    }
}
