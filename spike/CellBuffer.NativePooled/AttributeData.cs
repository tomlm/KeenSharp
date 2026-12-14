// Copy of CellBuffer.Baseline/AttributeData.cs (itself trimmed from XTerm.NET, MIT, Copyright (c) 2025 Tom Laird-McConnell).
using System;
using System.Runtime.InteropServices;

namespace CellBuffer.NativePooled;

/// <summary>Foreground, background and text attributes of a cell, packed in three ints.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct AttributeData : IEquatable<AttributeData>
{
    public int Fg;
    public int Bg;
    public int Extended;

    private const int BOLD = 1 << 0;
    private const int DIM = 1 << 1;
    private const int ITALIC = 1 << 2;
    private const int UNDERLINE = 1 << 3;
    private const int BLINK = 1 << 4;
    private const int INVERSE = 1 << 5;
    private const int INVISIBLE = 1 << 6;
    private const int STRIKETHROUGH = 1 << 7;

    public static AttributeData Default => new AttributeData { Fg = 256, Bg = 257, Extended = 0 };

    public AttributeData()
    {
        Fg = 256;
        Bg = 257;
        Extended = 0;
    }

    public AttributeData(int fg, int bg, int extended)
    {
        Fg = fg;
        Bg = bg;
        Extended = extended;
    }

    public readonly bool IsBold() => (Extended & BOLD) != 0;
    public readonly bool IsDim() => (Extended & DIM) != 0;
    public readonly bool IsItalic() => (Extended & ITALIC) != 0;
    public readonly bool IsUnderline() => (Extended & UNDERLINE) != 0;
    public readonly bool IsBlink() => (Extended & BLINK) != 0;
    public readonly bool IsInverse() => (Extended & INVERSE) != 0;
    public readonly bool IsInvisible() => (Extended & INVISIBLE) != 0;
    public readonly bool IsStrikethrough() => (Extended & STRIKETHROUGH) != 0;

    public void SetBold(bool value) => SetFlag(BOLD, value);
    public void SetDim(bool value) => SetFlag(DIM, value);
    public void SetItalic(bool value) => SetFlag(ITALIC, value);
    public void SetUnderline(bool value) => SetFlag(UNDERLINE, value);
    public void SetBlink(bool value) => SetFlag(BLINK, value);
    public void SetInverse(bool value) => SetFlag(INVERSE, value);
    public void SetInvisible(bool value) => SetFlag(INVISIBLE, value);
    public void SetStrikethrough(bool value) => SetFlag(STRIKETHROUGH, value);

    private void SetFlag(int flag, bool value)
    {
        if (value)
            Extended |= flag;
        else
            Extended &= ~flag;
    }

    public readonly int GetFgColor() => Fg & 0x1FFFFFF;
    public readonly int GetBgColor() => Bg & 0x1FFFFFF;
    public readonly int GetFgColorMode() => (Fg >> 25) & 1;
    public readonly int GetBgColorMode() => (Bg >> 25) & 1;

    public void SetFgColor(int color, int mode = 0) => Fg = (mode << 25) | (color & 0x1FFFFFF);
    public void SetBgColor(int color, int mode = 0) => Bg = (mode << 25) | (color & 0x1FFFFFF);

    public readonly bool Equals(AttributeData other) => Fg == other.Fg && Bg == other.Bg && Extended == other.Extended;
    public readonly override bool Equals(object? obj) => obj is AttributeData other && Equals(other);
    public readonly override int GetHashCode() => HashCode.Combine(Fg, Bg, Extended);
    public static bool operator ==(AttributeData left, AttributeData right) => left.Equals(right);
    public static bool operator !=(AttributeData left, AttributeData right) => !left.Equals(right);
}
