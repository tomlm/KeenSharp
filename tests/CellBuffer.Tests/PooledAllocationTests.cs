using CellBuffer.Pooled;
using CellBuffer.Tests.Infrastructure;
using KeenSharp.Testing;

namespace CellBuffer.Tests;

/// <summary>
/// The managed pooled terminal, on Keen#'s default backing, makes no GC allocations after warm-up: leases come from
/// KeenSharp.Core's Pool (ArrayPool-backed) and go back to it, including on the region scrolls where it returns a line
/// and takes a new one, as the baseline allocates one. Its memory is on the GC heap; the GC just never sees new garbage.
/// </summary>
public class PooledAllocationTests
{
    private static readonly AttributeData Red = new(1, 257, 0);

    private static PooledTerminal NewTerminal(int scrollback = 1000) => new(80, 24, scrollback);

    [Fact]
    public void Print_With_Wrap_And_Scroll_Does_Not_Allocate()
    {
        var terminal = NewTerminal();
        try
        {
            AllocAssert.Zero(ref terminal, static (ref PooledTerminal t) => t.Print("The quick brown fox jumps over the lazy dog. 0123456789 "u8, Red));
        }
        finally
        {
            terminal.Dispose();
        }
    }

    [Fact]
    public void Full_Screen_Scroll_At_Capacity_Makes_No_GC_Allocations_After_Warm_Up()
    {
        // Unlike the native pool, whose slab exists up front, the managed pool rents each line's array the first time
        // that many lines are out: growing scrollback is warm-up. 10 warm-up runs of 5 lines fill 30 lines of
        // scrollback; the measured runs recycle at capacity.
        var terminal = NewTerminal(scrollback: 30);
        try
        {
            AllocAssert.Zero(ref terminal, static (ref PooledTerminal t) => t.ScrollUp(5), warmup: 10);
            Assert.True(terminal.TrimmedLines > 0);
            Assert.Equal(terminal.Length, terminal.LeasesInUse);
        }
        finally
        {
            terminal.Dispose();
        }
    }

    [Fact]
    public void Growing_Scrollback_Again_After_Lines_Are_Returned_Makes_No_GC_Allocations()
    {
        // Once the pool has handed out an array, returning it keeps it: a shrink and regrow reuses every array.
        var terminal = NewTerminal(scrollback: 100);
        try
        {
            AllocAssert.Zero(ref terminal, static (ref PooledTerminal t) =>
            {
                t.ScrollUp(100);
                t.Resize(80, 10);
                t.Resize(80, 24);
            });
            Assert.Equal(terminal.Length, terminal.LeasesInUse);
        }
        finally
        {
            terminal.Dispose();
        }
    }

    [Fact]
    public void Erase_Does_Not_Allocate()
    {
        var terminal = NewTerminal();
        try
        {
            AllocAssert.Zero(ref terminal, static (ref PooledTerminal t) =>
            {
                t.EraseInLine(2);
                t.EraseInDisplay(0);
                t.EraseInDisplay(2);
            });
        }
        finally
        {
            terminal.Dispose();
        }
    }

    [Fact]
    public void Region_Scroll_Returns_And_Takes_Leases_Without_Allocating()
    {
        var terminal = NewTerminal();
        try
        {
            terminal.SetScrollRegion(2, 20);
            AllocAssert.Zero(ref terminal, static (ref PooledTerminal t) =>
            {
                t.ScrollUp(3);
                t.ScrollDown(2);
            });
            Assert.Equal(terminal.Length, terminal.LeasesInUse);
        }
        finally
        {
            terminal.Dispose();
        }
    }

    [Fact]
    public void Resize_Makes_No_GC_Allocations_After_Warm_Up()
    {
        var terminal = NewTerminal();
        try
        {
            AllocAssert.Zero(ref terminal, static (ref PooledTerminal t) =>
            {
                t.Resize(200, 50);
                t.Resize(80, 24);
            });
            Assert.Equal(terminal.Length, terminal.LeasesInUse);
        }
        finally
        {
            terminal.Dispose();
        }
    }

    [Fact]
    public void Dispose_Returns_Every_Lease_And_The_Ring()
    {
        var before = PooledTerminal.LiveCount;
        using (Buffers.Create(Buffers.Pooled, 10, 5, 5))
        {
            Assert.Equal(before + 1, PooledTerminal.LiveCount);
        }

        Assert.Equal(before, PooledTerminal.LiveCount);

        var terminal = NewTerminal();
        terminal.Dispose();
        terminal.Dispose();
        Assert.False(terminal.IsAllocated);
        Assert.Equal(0, terminal.LeasesInUse);
    }
}
