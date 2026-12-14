using System;
using CellBuffer.Keen;
using CellBuffer.Tests.Infrastructure;
using KeenSharp.Testing;

namespace CellBuffer.Tests;

/// <summary>
/// The Keen# port of the pooled terminal: no GC allocations after warm-up, except the line ring on a resize. The same
/// scenarios as <see cref="PooledAllocationTests"/>; here the compiler wrote every drop, so these also check that the
/// compiler-written drops return every buffer (one lease per line, nothing leaked or returned twice).
/// <para>
/// The ring is <c>new Line[n]</c> with no allocator in scope, which is a GC array, as in C# (design.md, "Arrays follow
/// <c>using new</c>"). The hand-written version rents it from <c>ArrayPool&lt;Line&gt;.Shared</c> instead, so it
/// stays at zero on a resize. The line buffers come from the pool in both.
/// </para>
/// </summary>
public class KeenAllocationTests
{
    private static readonly AttributeData Red = new(1, 257, 0);

    private static KeenTerminal NewTerminal(int scrollback = 1000) => new(80, 24, scrollback);

    [Fact]
    public void Print_With_Wrap_And_Scroll_Does_Not_Allocate()
    {
        var terminal = NewTerminal();
        try
        {
            AllocAssert.Zero(ref terminal, static (ref KeenTerminal t) => t.Print("The quick brown fox jumps over the lazy dog. 0123456789 "u8, Red));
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
            AllocAssert.Zero(ref terminal, static (ref KeenTerminal t) => t.ScrollUp(5), warmup: 10);
            Assert.True(terminal.TrimmedLines > 0);
            Assert.Equal(terminal.Length, terminal.LeasesInUse);
        }
        finally
        {
            terminal.Dispose();
        }
    }

    [Fact]
    public void Growing_Scrollback_Again_After_Lines_Are_Returned_Allocates_Only_The_Rings()
    {
        // Once the pool has handed out a buffer, returning it keeps it: a shrink and regrow reuses every line buffer.
        var terminal = NewTerminal(scrollback: 100);
        try
        {
            AssertOnlyRingsAllocated(ref terminal, rings: 2, static (ref KeenTerminal t) =>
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
            AllocAssert.Zero(ref terminal, static (ref KeenTerminal t) =>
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
            AllocAssert.Zero(ref terminal, static (ref KeenTerminal t) =>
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
    public void Resize_Allocates_Only_The_Rings_After_Warm_Up()
    {
        var terminal = NewTerminal();
        try
        {
            AssertOnlyRingsAllocated(ref terminal, rings: 2, static (ref KeenTerminal t) =>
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
        var before = KeenTerminal.LiveCount;
        using (Buffers.Create(Buffers.Keen, 10, 5, 5))
        {
            Assert.Equal(before + 1, KeenTerminal.LiveCount);
        }

        Assert.Equal(before, KeenTerminal.LiveCount);

        var terminal = NewTerminal();
        terminal.Dispose();
        terminal.Dispose();
        Assert.False(terminal.IsAllocated);
        Assert.Equal(0, terminal.LeasesInUse);
    }

    // After a warm-up run, the measured run may allocate the new line rings and nothing else. A ring entry is a few
    // words, so a ring of up to ~1,100 lines stays under 128 KB, while new line buffers (80 cols × 20 bytes each)
    // would pass that after about 80 lines.
    private delegate void Body(ref KeenTerminal terminal);

    private static void AssertOnlyRingsAllocated(ref KeenTerminal terminal, int rings, Body body)
    {
        body(ref terminal);
        var before = GC.GetAllocatedBytesForCurrentThread();
        body(ref terminal);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var limit = rings * 128 * 1024;
        Assert.InRange(allocated, 1, limit);
    }
}
