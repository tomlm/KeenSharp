using System;

namespace KeenSharp.Native.Tests;

public class NativePoolTests
{
    [Fact]
    public void Rent_Hands_Out_Zeroed_Slots_Of_The_Slot_Length()
    {
        using var pool = new NativePool<int>(capacity: 2, slotLength: 8);
        using var lease = pool.New();
        Assert.True(lease.IsAllocated);
        Assert.Equal(8, lease.Length);
        Assert.All(lease.Span.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(1, pool.InUse);
        Assert.Equal(1, pool.Available);
    }

    [Fact]
    public void Disposing_A_Lease_Returns_Its_Slot_Zeroed_For_The_Next_Renter()
    {
        using var pool = new NativePool<long>(capacity: 1, slotLength: 4);
        var first = pool.New();
        first.Span.Fill(7);
        first.Dispose();
        Assert.Equal(0, pool.InUse);

        using var second = pool.New();
        Assert.All(second.Span.ToArray(), value => Assert.Equal(0L, value));
    }

    [Fact]
    public void Single_Value_Pool_Exposes_Value_By_Reference()
    {
        using var pool = new NativePool<Point>(capacity: 4);
        using var lease = pool.New();
        lease.Value.X = 3;
        lease.Value.Y = 4;
        Assert.Equal(3, lease.Span[0].X);
        Assert.Equal(4, lease[0].Y);
    }

    [Fact]
    public void Slots_Do_Not_Overlap()
    {
        using var pool = new NativePool<byte>(capacity: 3, slotLength: 5);
        using var a = pool.New();
        using var b = pool.New();
        using var c = pool.New();
        a.Span.Fill(1);
        b.Span.Fill(2);
        c.Span.Fill(3);
        Assert.All(a.Span.ToArray(), value => Assert.Equal(1, value));
        Assert.All(b.Span.ToArray(), value => Assert.Equal(2, value));
        Assert.All(c.Span.ToArray(), value => Assert.Equal(3, value));
    }

    [Fact]
    public void Exhausted_Pool_Throws_From_New_And_Fails_TryNew()
    {
        using var pool = new NativePool<int>(capacity: 1);
        using var held = pool.New();
        Assert.False(pool.TryNew(out var none));
        Assert.False(none.IsAllocated);
        var ex = Assert.Throws<InvalidOperationException>(() => RentFrom(pool));
        Assert.Contains("All 1 slots", ex.Message);
    }

    [Fact]
    public void Returning_A_Slot_Twice_Through_A_Copy_Throws()
    {
        using var pool = new NativePool<int>(capacity: 2);
        var lease = pool.New();
        var copy = lease;
        lease.Dispose();
        lease.Dispose(); // the same lease: a no-op
        Assert.Throws<InvalidOperationException>(() => copy.Dispose());
        Assert.Equal(0, pool.InUse);
    }

    [Fact]
    public void Default_And_Disposed_Pools_Report_Nothing_And_Refuse_New()
    {
        var pool = new NativePool<int>(capacity: 2);
        pool.Dispose();
        pool.Dispose();
        Assert.False(pool.IsAllocated);
        Assert.Equal(0, pool.Capacity);
        Assert.Throws<ObjectDisposedException>(() => pool.TryNew(out _));

        var lease = default(NativeLease<int>);
        Assert.False(lease.IsAllocated);
        Assert.True(lease.Span.IsEmpty);
        Assert.Throws<InvalidOperationException>(() => lease.Value);
        lease.Dispose();
    }

    [Fact]
    public void Invalid_Sizes_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativePool<int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NativePool<int>(1, slotLength: 0));
    }

    [Fact]
    public void Renting_And_Returning_Makes_No_GC_Allocations()
    {
        using var pool = new NativePool<int>(capacity: 16, slotLength: 64);
        Cycle(pool);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Cycle(pool);
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());

        static void Cycle(NativePool<int> pool)
        {
            using var a = pool.New();
            using var b = pool.New();
            a.Span.Fill(1);
            b[3] = a[2];
        }
    }

    [Fact]
    public void Rent_And_Return_By_Token_Take_And_Give_Back_A_Zeroed_Prefix_Of_A_Slot()
    {
        var pool = new NativePool<int>(capacity: 1, slotLength: 8);
        try
        {
            var span = pool.Rent(3, out var token);
            Assert.Equal(3, span.Length);
            Assert.All(span.ToArray(), x => Assert.Equal(0, x));
            span.Fill(7);
            Assert.Equal(1, pool.InUse);
            Assert.Throws<InvalidOperationException>(() => pool.Rent(1, out _));
            pool.Return(token);
            Assert.Equal(0, pool.InUse);
            Assert.Throws<InvalidOperationException>(() => pool.Return(token));
            pool.Return(default);
            Assert.Throws<ArgumentOutOfRangeException>(() => pool.Rent(9, out _));
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public void Generic_Callers_Rent_Through_IBufferPool()
    {
        static int Sum<TPool>(ref TPool pool)
            where TPool : struct, IBufferPool<int>
        {
            var span = pool.Rent(4, out var token);
            try
            {
                span.Fill(3);
                var sum = 0;
                foreach (var x in span)
                {
                    sum += x;
                }

                return sum;
            }
            finally
            {
                pool.Return(token);
            }
        }

        var native = new NativePool<int>(capacity: 1, slotLength: 4);
        var managed = new Pool<int>(capacity: 1, slotLength: 4);
        try
        {
            Assert.Equal(12, Sum(ref native));
            Assert.Equal(12, Sum(ref managed));
            Assert.Equal(0, native.InUse + managed.InUse);
        }
        finally
        {
            native.Dispose();
            managed.Dispose();
        }
    }

    private static NativeLease<int> RentFrom(NativePool<int> pool) => pool.New();

    private struct Point
    {
        public int X;
        public int Y;
    }
}
