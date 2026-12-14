using System;
using System.Buffers;
using System.Collections.Generic;

namespace KeenSharp.Core.Tests;

/// <summary>
/// <see cref="OwnedArray{T}"/> and <see cref="OwnerArray{T}"/>, what Keen# lowers <c>T[]</c> to (lowering rule 6), and
/// <see cref="Pool{T}.New(int)"/>, what <c>new T[n]</c> calls when a pool serves <c>T[]</c> (rule 8).
/// </summary>
public class OwnedArrayTests
{
    [Fact]
    public void Rent_Gives_Zeroed_Elements_Of_The_Requested_Length()
    {
        // Dirty an array in the shared pool first: a rented array must still come back zeroed.
        var dirty = ArrayPool<int>.Shared.Rent(10);
        dirty.AsSpan().Fill(7);
        ArrayPool<int>.Shared.Return(dirty);

        using var array = OwnedArray<int>.Rent(10);
        Assert.True(array.IsAllocated);
        Assert.Equal(10, array.Length);
        Assert.Equal(10, array.Span.Length);
        Assert.Equal(10, array.Memory.Length);
        Assert.All(array.Span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void Reads_Like_An_Array()
    {
        using var array = OwnedArray<int>.Rent(5);
        for (var i = 0; i < array.Length; i++)
        {
            array[i] = i * 10;
        }

        array[4]++;
        Assert.Equal(41, array[^1]);
        Assert.Equal([10, 20], array[1..3].ToArray());
        Assert.Equal([20, 30], array.AsSpan(2, 2).ToArray());
        Assert.Equal([30, 41], array.AsSpan(3).ToArray());

        var sum = 0;
        foreach (var value in array)
        {
            sum += value;
        }

        Assert.Equal(101, sum);
        foreach (ref var value in array)
        {
            value = 1;
        }

        Assert.Equal(5, array.Span.ToArray().Length);
        Assert.All(array.Span.ToArray(), value => Assert.Equal(1, value));
    }

    [Fact]
    public void Indexing_Past_The_Length_Throws_Even_When_The_Rented_Array_Is_Longer()
    {
        var array = OwnedArray<byte>.Rent(3); // ArrayPool rounds up to 16
        try
        {
            var threw = false;
            try
            {
                array[3] = 1;
            }
            catch (IndexOutOfRangeException)
            {
                threw = true;
            }

            Assert.True(threw);
        }
        finally
        {
            array.Dispose();
        }
    }

    [Fact]
    public void Dispose_Empties_The_Array_And_Is_Safe_Twice()
    {
        var array = OwnedArray<int>.Rent(4);
        array.Dispose();
        Assert.False(array.IsAllocated);
        Assert.Equal(0, array.Length);
        array.Dispose();
        Assert.False(default(OwnedArray<int>).IsAllocated);
    }

    [Fact]
    public void Is_An_IMemoryOwner()
    {
        IMemoryOwner<char> owner = OwnedArray<char>.Rent(3);
        using (owner)
        {
            owner.Memory.Span[0] = 'k';
            Assert.Equal(3, owner.Memory.Length);
            Assert.Equal('k', owner.Memory.Span[0]);
        }
    }

    [Fact]
    public void Pool_New_With_A_Length_Hands_Out_That_Many_Elements()
    {
        using var pool = new Pool<int>(capacity: 2, slotLength: 8);
        using var lease = pool.New(5);
        Assert.Equal(5, lease.Length);
        Assert.Equal(5, lease.Span.Length);
        Assert.Equal(1, pool.InUse);
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.New(9));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.New(-1));
        Assert.Equal(1, pool.InUse);
    }

    [Fact]
    public void A_Pool_Backed_Array_Returns_Its_Buffer_To_The_Pool()
    {
        using var pool = new Pool<int>(capacity: 1, slotLength: 8);
        var array = new OwnedArray<int>(pool.New(6));
        Assert.Equal(1, pool.InUse);
        Assert.Equal(6, array.Length);
        array.Span.Fill(3);
        array.Dispose();
        Assert.Equal(0, pool.InUse);

        using var again = new OwnedArray<int>(pool.New(8));
        Assert.All(again.Span.ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void A_Copy_Of_A_Pool_Backed_Array_Cannot_Return_It_Twice()
    {
        using var pool = new Pool<int>(capacity: 2, slotLength: 4);
        var array = new OwnedArray<int>(pool.New(4));
        var copy = array;
        array.Dispose();
        Assert.Throws<InvalidOperationException>(() => copy.Dispose());
    }

    [Fact]
    public void An_Owner_Array_Drops_Every_Element_Then_Returns_Its_Buffer()
    {
        var log = new List<string>();
        var array = OwnerArray<Probe>.Rent(3);
        array[0] = new Probe(log, "a");
        array[2] = new Probe(log, "c");
        array.Dispose();
        Assert.Equal(["drop a", "drop c"], log);
        Assert.False(array.IsAllocated);

        array.Dispose();
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public void An_Owner_Array_Of_Structs_Drops_Them_Without_Boxing()
    {
        using var pool = new Pool<byte>(capacity: 3, slotLength: 4);
        var array = OwnerArray<Lease<byte>>.Rent(2);
        array[0] = pool.New();
        array[1] = pool.New();
        Assert.Equal(2, pool.InUse);
        array.Dispose();
        Assert.Equal(0, pool.InUse);
    }

    [Fact]
    public void An_Owner_Array_Can_Come_From_A_Pool()
    {
        var log = new List<string>();
        using var pool = new Pool<Probe>(capacity: 1, slotLength: 4);
        var array = new OwnerArray<Probe>(pool.New(2));
        array[1] = new Probe(log, "b");
        Assert.Equal(2, array.Length);
        Assert.Equal(1, pool.InUse);
        array.Dispose();
        Assert.Equal(["drop b"], log);
        Assert.Equal(0, pool.InUse);
    }

    private sealed class Probe(List<string> log, string name) : IDisposable
    {
        public void Dispose() => log.Add("drop " + name);
    }
}
