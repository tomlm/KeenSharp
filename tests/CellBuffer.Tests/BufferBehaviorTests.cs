using System.Linq;
using CellBuffer.Tests.Infrastructure;

namespace CellBuffer.Tests;

/// <summary>
/// Behavior both buffers must share. The first group is ported from XTerm.NET's BufferTests (scrolling beyond
/// the viewport, capacity, content placement, resize line lengths); the rest cover the paths the spike rewrote.
/// </summary>
public class BufferBehaviorTests
{
    // ---- Ported from XTerm.NET.Tests/Buffer/BufferTests.cs ----

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void ScrollUp_BeyondViewport_IncrementsYBase(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 24, 1000);
        buffer.ScrollUp(10);
        Assert.Equal(10, buffer.YBase);
        Assert.Equal(10, buffer.YDisp);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void ScrollUp_YDispDoesNotFollow_WhenScrolledUp(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 24, 1000);
        buffer.ScrollUp(10);
        buffer.ViewportY = 0;
        buffer.ScrollUp(5);
        Assert.Equal(0, buffer.YDisp);
        Assert.Equal(15, buffer.YBase);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void ScrollUp_BufferLengthGrows_UntilMaxCapacity(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 10, 20);
        Assert.Equal(10, buffer.Length);
        buffer.ScrollUp(15);
        Assert.Equal(25, buffer.Length);
        Assert.Equal(15, buffer.YBase);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void ScrollUp_AtMaxCapacity_RecyclesOldestLines(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 5, 5);
        buffer.ScrollUp(5);
        Assert.Equal(10, buffer.Length);
        Assert.Equal(5, buffer.YBase);

        buffer.ScrollUp(3);
        Assert.Equal(10, buffer.Length);
        Assert.Equal(5, buffer.YBase);
        Assert.Equal(3, buffer.TrimmedLines);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void ScrollUp_ContentPlacedCorrectly_InActiveArea(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 5, 100);
        buffer.SetCell(0, 0, 'A', 1);
        buffer.ScrollUp(1);
        Assert.Equal('A', buffer.Cell(0, 0).CodePoint);
        Assert.Equal(' ', buffer.Cell(buffer.YBase + buffer.Rows - 1, 0).CodePoint);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void ScrollUp_PreservesScrollbackContent(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 5, 100);
        for (var i = 0; i < 5; i++)
            buffer.SetCell(0, i, 'A' + i, 1);

        buffer.ScrollUp(3);
        Assert.Equal("ABC", string.Concat(Enumerable.Range(0, 3).Select(i => (char)buffer.Cell(i, 0).CodePoint)));
        Assert.Equal('D', buffer.Cell(buffer.YBase, 0).CodePoint);
        Assert.Equal('E', buffer.Cell(buffer.YBase + 1, 0).CodePoint);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void ScrollUp_WithWrapped_SetsWrappedFlag(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 24, 1000);
        buffer.ScrollUp(1, isWrapped: true);
        Assert.True(buffer.IsWrapped(buffer.YBase + buffer.Rows - 1));
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Resize_GrowsColumns_UpdatesLineLengths(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 24, 1000);
        buffer.Resize(120, 24);
        Assert.All(Enumerable.Range(0, buffer.Length), i => Assert.Equal(120, buffer.LineWidth(i)));
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Resize_ShrinksColumns_UpdatesLineLengths(string impl)
    {
        using var buffer = Buffers.Create(impl, 120, 24, 1000);
        buffer.Resize(60, 24);
        Assert.All(Enumerable.Range(0, buffer.Length), i => Assert.Equal(60, buffer.LineWidth(i)));
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void SetScrollRegion_ClampsToBufferBounds(string impl)
    {
        using var buffer = Buffers.Create(impl, 80, 24, 1000);
        buffer.SetScrollRegion(-5, 100);
        Assert.Equal(0, buffer.ScrollTop);
        Assert.Equal(23, buffer.ScrollBottom);
        buffer.SetScrollRegion(10, 5);
        Assert.Equal(10, buffer.ScrollTop);
        Assert.Equal(10, buffer.ScrollBottom);
    }

    // ---- The rewritten paths ----

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Print_Wraps_And_Marks_The_Continuation(string impl)
    {
        using var buffer = Buffers.Create(impl, 5, 3, 10);
        buffer.Print("abcdefgh");
        Assert.Equal(["abcde", "fgh", ""], buffer.Lines().ToArray());
        Assert.False(buffer.IsWrapped(0));
        Assert.True(buffer.IsWrapped(1));
        Assert.Equal(3, buffer.X);
        Assert.Equal(1, buffer.Y);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Print_At_Bottom_Scrolls_Into_Scrollback(string impl)
    {
        using var buffer = Buffers.Create(impl, 4, 2, 10);
        buffer.Print("aaaabbbbcccc");
        Assert.Equal(["aaaa", "bbbb", "cccc"], buffer.Lines().ToArray());
        Assert.Equal(1, buffer.YBase);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Partial_Region_ScrollUp_Moves_Only_The_Region(string impl)
    {
        using var buffer = Buffers.Create(impl, 3, 5, 10);
        for (var i = 0; i < 5; i++)
            buffer.SetCell(0, i, '0' + i, 1);

        buffer.SetEraseAttributes(1, 2, 0);
        buffer.SetScrollRegion(1, 3);
        buffer.ScrollUp(1);

        Assert.Equal(["0", "2", "3", "", "4"], buffer.Lines().ToArray());
        Assert.Equal(new CellView(' ', 1, 1, 2, 0), buffer.Cell(3, 0));
        Assert.Equal(0, buffer.YBase);
        Assert.Equal(5, buffer.Length);
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void ScrollDown_Inserts_Blank_At_Region_Top(string impl)
    {
        using var buffer = Buffers.Create(impl, 3, 5, 10);
        for (var i = 0; i < 5; i++)
            buffer.SetCell(0, i, '0' + i, 1);

        buffer.SetScrollRegion(1, 3);
        buffer.ScrollDown(2);
        Assert.Equal(["0", "", "", "1", "4"], buffer.Lines().ToArray());
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Erase_Uses_Erase_Attributes(string impl)
    {
        using var buffer = Buffers.Create(impl, 6, 2, 0);
        buffer.Print("abcdef");
        buffer.SetCursor(2, 0);
        buffer.SetEraseAttributes(9, 10, 0);
        buffer.EraseInLine(0);
        Assert.Equal("ab", buffer.Text(0));
        Assert.Equal(new CellView(' ', 1, 9, 10, 0), buffer.Cell(0, 2));
        Assert.Equal(new CellView('b', 1, 256, 257, 0), buffer.Cell(0, 1));
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Erase_Widens_Over_A_Split_Wide_Cell(string impl)
    {
        using var buffer = Buffers.Create(impl, 6, 1, 0);
        buffer.Print("ab");
        buffer.SetCell(2, 0, 0x4E2D, 2);
        buffer.SetCell(3, 0, 0, 0);
        buffer.SetCursor(3, 0);
        buffer.EraseInLine(0);
        Assert.Equal("ab", buffer.Text(0));
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Resize_Fewer_Rows_Keeps_Cursor_Line_On_Screen(string impl)
    {
        using var buffer = Buffers.Create(impl, 4, 6, 10);
        for (var i = 0; i < 5; i++)
        {
            buffer.Print(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            buffer.CarriageReturn();
            buffer.LineFeed();
        }

        buffer.Resize(4, 3);
        Assert.Equal(3, buffer.Rows);
        Assert.Equal(2, buffer.Y);
        Assert.Equal("4", buffer.Text(buffer.YBase + buffer.Y - 1));
    }

    [Theory, MemberData(nameof(Buffers.Both), MemberType = typeof(Buffers))]
    public void Resize_Smaller_Scrollback_Trims_Oldest(string impl)
    {
        using var buffer = Buffers.Create(impl, 4, 2, 6);
        buffer.Print("aaaabbbbccccddddeeee");
        Assert.Equal(5, buffer.Length);

        buffer.Resize(4, 1);
        Assert.Equal(7, buffer.MaxLength);
        Assert.Equal("eeee", buffer.Text(buffer.YBase));
    }
}
