namespace KeenSharp.Native.Tests;

/// <summary>Native classes' debug check: a word after each struct holds its arena's generation.</summary>
public unsafe class ArenaGenerationTests
{
    private struct Node
    {
        public long Value;
        public int Count;
    }

    [Fact]
    public void The_Generation_Word_Holds_The_Arena_Generation_Until_A_Reset()
    {
        var arena = new NativeArena();
        try
        {
            var node = Allocator.NewObjectWithGeneration<Node, NativeArena>(ref arena);
            Assert.Equal(0, (nint)node % sizeof(long));
            Assert.Equal(0L, node->Value);
            Assert.Equal(arena.Generation, Allocator.GenerationOf(node));
            Allocator.GenerationOf(node).ThrowIfStale("Node");

            node->Value = 42;
            node->Count = 7;
            var second = Allocator.NewObjectWithGeneration<Node, NativeArena>(ref arena);
            Assert.Equal(42L, node->Value);   // the generation word doesn't overlap the next struct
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
    public void Generic_Callers_Allocate_Native_Structs_Through_IArena()
    {
        static Node* Make<TArena>(ref TArena arena, long value)
            where TArena : struct, IArena
        {
            var node = Allocator.NewObject<Node, TArena>(ref arena);
            node->Value = value;
            return node;
        }

        var arena = new NativeArena();
        try
        {
            var a = Make(ref arena, 1);
            var b = Make(ref arena, 2);
            Assert.Equal(1L, a->Value);
            Assert.Equal(2L, b->Value);
            Assert.Equal(0, (nint)a % sizeof(long));
            Assert.Throws<System.NotSupportedException>(() => arena.NewObject<ManagedLeaf>());
        }
        finally
        {
            arena.Dispose();
        }
    }

    private sealed class ManagedLeaf : IArenaObject<ManagedLeaf>
    {
        public static ManagedLeaf CreateForArena() => new();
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
