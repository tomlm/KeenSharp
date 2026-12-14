using CellBuffer.NoGC;
using CellBuffer.Tests.Infrastructure;
using KeenSharp.Testing;

namespace CellBuffer.Tests;

/// <summary>
/// The NoGC grid makes no GC allocations on any operation, including the ones the baseline allocates on.
/// </summary>
public class AllocationTests
{
    private static readonly AttributeData Red = new(1, 257, 0);

    private static TerminalGrid NewGrid(int scrollback = 1000) => new(80, 24, scrollback);

    [Fact]
    public void Print_With_Wrap_And_Scroll_Does_Not_Allocate()
    {
        var grid = NewGrid();
        try
        {
            AllocAssert.Zero(ref grid, static (ref TerminalGrid g) => g.Print("The quick brown fox jumps over the lazy dog. 0123456789 "u8, Red));
        }
        finally
        {
            grid.Dispose();
        }
    }

    [Fact]
    public void Full_Screen_Scroll_Before_And_At_Capacity_Does_Not_Allocate()
    {
        var grid = NewGrid(scrollback: 30);
        try
        {
            // 3 warm-up + 10 measured runs of 5 lines: crosses from growing scrollback into recycling.
            AllocAssert.Zero(ref grid, static (ref TerminalGrid g) => g.ScrollUp(5));
            Assert.True(grid.TrimmedLines > 0);
        }
        finally
        {
            grid.Dispose();
        }
    }

    [Fact]
    public void Partial_Region_Scroll_Does_Not_Allocate()
    {
        var grid = NewGrid();
        try
        {
            grid.SetScrollRegion(2, 20);
            AllocAssert.Zero(ref grid, static (ref TerminalGrid g) =>
            {
                g.ScrollUp(3);
                g.ScrollDown(2);
            });
        }
        finally
        {
            grid.Dispose();
        }
    }

    [Fact]
    public void Erase_Does_Not_Allocate()
    {
        var grid = NewGrid();
        try
        {
            AllocAssert.Zero(ref grid, static (ref TerminalGrid g) =>
            {
                g.EraseInLine(2);
                g.EraseInDisplay(0);
                g.EraseInDisplay(2);
            });
        }
        finally
        {
            grid.Dispose();
        }
    }

    [Fact]
    public void Resize_Does_Not_Allocate_On_The_GC_Heap()
    {
        var grid = NewGrid();
        try
        {
            AllocAssert.Zero(ref grid, static (ref TerminalGrid g) =>
            {
                g.Resize(200, 50);
                g.Resize(80, 24);
            });
        }
        finally
        {
            grid.Dispose();
        }
    }

    [Fact]
    public void Baseline_Allocates_On_The_Same_Partial_Region_Scroll()
    {
        // The contrast the spike is about: the same operation on the original buffer.
        var buffer = new Baseline.TerminalBuffer(80, 24, 1000);
        buffer.SetScrollRegion(2, 20);
        var bytes = AllocAssert.Measure(() => buffer.ScrollUp(3));
        Assert.True(bytes > 0, $"baseline allocated {bytes} bytes");
    }

    [Fact]
    public void Dispose_Frees_And_Is_Idempotent()
    {
        var before = TerminalGrid.LiveCount;
        var grid = NewGrid();
        Assert.Equal(before + 1, TerminalGrid.LiveCount);
        Assert.True(grid.IsAllocated);

        grid.Dispose();
        grid.Dispose();
        Assert.False(grid.IsAllocated);
        Assert.Equal(before, TerminalGrid.LiveCount);
    }

    [Fact]
    public void Test_Adapters_Leave_No_Live_Grids()
    {
        var before = TerminalGrid.LiveCount;
        using (Buffers.Create(Buffers.NoGC, 10, 5, 5))
        {
            Assert.Equal(before + 1, TerminalGrid.LiveCount);
        }

        Assert.Equal(before, TerminalGrid.LiveCount);
    }
}
