// Copy of CellBuffer.Baseline/BufferCell.cs (itself trimmed from XTerm.NET, MIT, Copyright (c) 2025 Tom Laird-McConnell).
using System;

namespace CellBuffer.NativePooled;

/// <summary>One cell of the terminal grid.</summary>
public struct BufferCell : IEquatable<BufferCell>
{
    public int Width = 0;
    public AttributeData Attributes = AttributeData.Default;
    public int CodePoint = 0;

    public static BufferCell Empty => new BufferCell();

    public static BufferCell Space => new BufferCell { Width = 1, Attributes = AttributeData.Default, CodePoint = 0x20 };

    public BufferCell()
    {
        Attributes = AttributeData.Default;
    }

    public BufferCell(int codePoint, int width, AttributeData attributes)
    {
        CodePoint = codePoint;
        Width = width;
        Attributes = attributes;
    }

    public bool IsEmpty() => CodePoint == Empty.CodePoint;

    public bool IsSpace() => CodePoint == Space.CodePoint;

    public bool Equals(BufferCell other)
        => CodePoint == other.CodePoint && Width == other.Width && Attributes.Equals(other.Attributes);

    public override bool Equals(object? obj) => obj is BufferCell other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(CodePoint, Width, Attributes);
    public static bool operator ==(BufferCell left, BufferCell right) => left.Equals(right);
    public static bool operator !=(BufferCell left, BufferCell right) => !left.Equals(right);
}
