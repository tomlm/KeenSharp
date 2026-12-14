using CellBuffer.NativePooled;
using CellBuffer.Tests.Infrastructure;
using KeenSharp.Testing;

namespace CellBuffer.Tests;

/// <summary>
/// The native-pooled terminal makes no GC allocations either: taking and returning leases happens in native memory,
/// including on the region scrolls where it returns a line and takes a new one, as the baseline allocates one.
/// </summary>
public class NativePooledAllocationTests
{
    private static readonly AttributeData Red = new(1, 257, 0);

    private static NativePooledTerminal NewTerminal(int scrollback = 1000) => new(80, 24, scrollback);

    [Fact]
    public void Print_With_Wrap_And_Scroll_Does_Not_Allocate()
    {
        var terminal = NewTerminal();
        try
        {
            AllocAssert.Zero(ref terminal, static (ref NativePooledTerminal t) => t.Print("The quick brown fox jumps over the lazy dog. 0123456789 "u8, Red));
        }
        finally
        {
            terminal.Dispose();
        }
    }

    [Fact]
    public void Full_Screen_Scroll_Before_And_At_Capacity_Does_Not_Allocate()
    {
        var terminal = NewTerminal(scrollback: 30);
        try
        {
            AllocAssert.Zero(ref terminal, static (ref NativePooledTerminal t) => t.ScrollUp(5));
            Assert.True(terminal.TrimmedLines > 0);
            Assert.Equal(terminal.Length, terminal.LeasesInUse);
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
            AllocAssert.Zero(ref terminal, static (ref NativePooledTerminal t) =>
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
    public void Resize_Moves_To_A_New_Pool_Without_Allocating_On_The_GC_Heap()
    {
        var terminal = NewTerminal();
        try
        {
            AllocAssert.Zero(ref terminal, static (ref NativePooledTerminal t) =>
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
    public void Dispose_Returns_Every_Lease_And_Frees_The_Pool()
    {
        var before = NativePooledTerminal.LiveCount;
        using (Buffers.Create(Buffers.NativePooled, 10, 5, 5))
        {
            Assert.Equal(before + 1, NativePooledTerminal.LiveCount);
        }

        Assert.Equal(before, NativePooledTerminal.LiveCount);

        var terminal = NewTerminal();
        terminal.Dispose();
        terminal.Dispose();
        Assert.False(terminal.IsAllocated);
        Assert.Equal(0, terminal.LeasesInUse);
    }
}
