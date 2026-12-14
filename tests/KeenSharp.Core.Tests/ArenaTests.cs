using System;

namespace KeenSharp.Core.Tests;

public class ArenaTests
{
    [Fact]
    public unsafe void Allocations_Are_Zeroed_Aligned_And_Distinct()
    {
        using var arena = new Arena(chunkSize: 256);
        ref var a = ref arena.New<long>();
        var span = arena.NewArray<byte>(3);
        ref var b = ref arena.New<int>();

        Assert.Equal(0L, a);
        Assert.All(span.ToArray(), value => Assert.Equal(0, value));
        a = -1;
        span.Fill(0xFF);
        Assert.Equal(0, b);

        fixed (long* pa = &a)
        fixed (byte* ps = span)
        fixed (int* pb = &b)
        {
            Assert.Equal(0, (nint)pa % 16);
            Assert.Equal(0, (nint)ps % 16);
            Assert.Equal(0, (nint)pb % 16);
        }
    }

    [Fact]
    public void Grows_By_Chunks_And_Gives_Large_Allocations_Their_Own()
    {
        using var arena = new Arena(chunkSize: 128);
        for (var i = 0; i < 20; i++)
        {
            arena.NewArray<byte>(48);
        }

        Assert.Equal(20 * 48, arena.Allocated);
        Assert.True(arena.Reserved >= arena.Allocated);

        var large = arena.NewArray<int>(1000);
        Assert.Equal(1000, large.Length);
        large.Fill(5);
        Assert.Equal(5, large[999]);
    }

    [Fact]
    public void Reset_Frees_Everything_And_Keeps_The_First_Chunk()
    {
        using var arena = new Arena(chunkSize: 128);
        for (var i = 0; i < 10; i++)
        {
            arena.NewArray<byte>(100);
        }

        arena.Reset();
        Assert.Equal(0, arena.Allocated);
        Assert.Equal(128, arena.Reserved);

        var again = arena.NewArray<byte>(64);
        Assert.All(again.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(64, arena.Allocated);
    }

    [Fact]
    public void Disposed_Arena_Refuses_To_Allocate()
    {
        var arena = new Arena();
        arena.Dispose();
        arena.Dispose();
        Assert.False(arena.IsAllocated);
        Assert.Equal(0, arena.Reserved);
        Assert.Throws<ObjectDisposedException>(() => arena.NewArray<int>(1));
        Assert.Throws<ObjectDisposedException>(() => arena.Reset());
    }

    [Fact]
    public void Parameterless_Constructor_Allocates_With_The_Default_Chunk_Size()
    {
        using var arena = new Arena();
        Assert.True(arena.IsAllocated);
        Assert.Equal(Arena.DefaultChunkSize, arena.ChunkSize);
    }

    [Fact]
    public void Invalid_Arguments_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Arena(chunkSize: 8));
        using var arena = new Arena();
        Assert.Throws<ArgumentOutOfRangeException>(() => arena.NewArray<int>(-1));
        Assert.True(arena.NewArray<int>(0).IsEmpty);
    }

    [Fact]
    public void Allocating_And_Resetting_Makes_No_GC_Allocations()
    {
        using var arena = new Arena(chunkSize: 4096);
        Cycle(arena);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Cycle(arena);
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());

        static void Cycle(Arena arena)
        {
            arena.NewArray<int>(100).Fill(1);
            arena.New<long>() = 2;
            arena.Reset();
        }
    }
}
