using System;
using System.IO;
using System.Threading.Tasks;

namespace KeenSharp.Core.Tests;

public class PoolTests
{
    [Fact]
    public void Rent_Gives_An_Exact_Length_Zeroed_Lease_From_The_Shared_Pool()
    {
        // Dirty a shared array first: a rented lease must still start zeroed, and be exactly the length asked for.
        var dirty = System.Buffers.ArrayPool<byte>.Shared.Rent(10);
        dirty.AsSpan().Fill(7);
        System.Buffers.ArrayPool<byte>.Shared.Return(dirty);

        var lease = Lease<byte>.Rent(10);
        Assert.True(lease.IsAllocated);
        Assert.Equal(10, lease.Length);
        Assert.Equal(10, lease.Memory.Length);
        Assert.All(lease.Span.ToArray(), value => Assert.Equal(0, value));
        lease.Dispose();
        Assert.False(lease.IsAllocated);
        lease.Dispose();
    }

    [Fact]
    public void A_Rented_Lease_Of_References_Is_Cleared_On_Return_So_The_Pool_Keeps_Nothing_Alive()
    {
        var lease = Lease<object?>.Rent(4);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray<object?>(lease.Memory, out var segment));
        var array = segment.Array!;
        lease[0] = new object();
        lease[3] = "kept";
        lease.Dispose();

        // The array is back in ArrayPool<object>.Shared; nothing in it may keep the old objects reachable.
        Assert.All(array, item => Assert.Null(item));
    }

    [Fact]
    public void An_Owned_Array_Over_A_Rented_Lease_Clears_References_On_Return()
    {
        var owned = new OwnedArray<object?>(Lease<object?>.Rent(2));
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray<object?>(owned.Memory, out var segment));
        var array = segment.Array!;
        owned[1] = new object();
        owned.Dispose();
        Assert.All(array, item => Assert.Null(item));
    }

    [Fact]
    public void A_Rented_Lease_Can_Become_An_Owned_Array()
    {
        var array = new OwnedArray<byte>(Lease<byte>.Rent(3));
        Assert.Equal(3, array.Length);
        array[2] = 9;
        Assert.Equal(9, array.Span[2]);
        array.Dispose();
        Assert.False(array.IsAllocated);
    }

    [Fact]
    public void New_Hands_Out_Zeroed_Buffers_Of_The_Slot_Length()
    {
        using var pool = new Pool<int>(capacity: 2, slotLength: 8);
        using var lease = pool.New();
        Assert.True(lease.IsAllocated);
        Assert.Equal(8, lease.Length);
        Assert.Equal(8, lease.Span.Length);
        Assert.Equal(8, lease.Memory.Length);
        Assert.All(lease.Span.ToArray(), value => Assert.Equal(0, value));
        Assert.Equal(1, pool.InUse);
        Assert.Equal(1, pool.Available);
    }

    [Fact]
    public void Disposing_A_Lease_Returns_Its_Buffer_Zeroed_For_The_Next_Renter()
    {
        using var pool = new Pool<long>(capacity: 1, slotLength: 4);
        var first = pool.New();
        first.Span.Fill(7);
        first.Dispose();
        Assert.Equal(0, pool.InUse);

        using var second = pool.New();
        Assert.All(second.Span.ToArray(), value => Assert.Equal(0L, value));
    }

    [Fact]
    public void Returned_Arrays_Are_Reused()
    {
        using var pool = new Pool<byte>(capacity: 1, slotLength: 100);
        var first = pool.New();
        var memory = first.Memory;
        first.Dispose();

        using var second = pool.New();
        second.Span[0] = 42;
        Assert.Equal(42, memory.Span[0]); // the same array came back: nothing new was allocated
    }

    [Fact]
    public void Single_Value_Pool_Exposes_Value_By_Reference()
    {
        using var pool = new Pool<Point>(capacity: 4);
        using var lease = pool.New();
        lease.Value.X = 3;
        lease.Value.Y = 4;
        Assert.Equal(3, lease.Span[0].X);
        Assert.Equal(4, lease[0].Y);
    }

    [Fact]
    public void Buffers_Do_Not_Overlap()
    {
        using var pool = new Pool<byte>(capacity: 3, slotLength: 5);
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
    public void Reference_Types_Are_Allowed_And_Cleared_On_Return()
    {
        using var pool = new Pool<string>(capacity: 1, slotLength: 2);
        var lease = pool.New();
        lease[0] = "kept alive only by the lease";
        var memory = lease.Memory;
        lease.Dispose();
        Assert.Null(memory.Span[0]);
    }

    [Fact]
    public async Task Memory_Works_With_Memory_Based_Apis_Directly()
    {
        var data = new byte[] { 1, 2, 3, 4, 5 };
        using var pool = new Pool<byte>(capacity: 1, slotLength: 16);
        using var lease = pool.New();
        using var stream = new MemoryStream(data);
        var read = await stream.ReadAsync(lease.Memory);
        Assert.Equal(5, read);
        Assert.Equal(data, lease.Span[..read].ToArray());
    }

    [Fact]
    public void Exhausted_Pool_Throws_From_New_And_Fails_TryNew()
    {
        using var pool = new Pool<int>(capacity: 1);
        using var held = pool.New();
        Assert.False(pool.TryNew(out var none));
        Assert.False(none.IsAllocated);
        var ex = Assert.Throws<InvalidOperationException>(() => NewFrom(pool));
        Assert.Contains("All 1 leases", ex.Message);
    }

    [Fact]
    public void Returning_A_Buffer_Twice_Through_A_Copy_Throws()
    {
        using var pool = new Pool<int>(capacity: 2);
        var lease = pool.New();
        var copy = lease;
        lease.Dispose();
        lease.Dispose(); // the same lease: a no-op
        Assert.Throws<InvalidOperationException>(() => copy.Dispose());
        Assert.Equal(0, pool.InUse);
    }

    [Fact]
    public void A_Stale_Copy_Cannot_Return_The_Slot_After_Someone_Else_Takes_It()
    {
        using var pool = new Pool<int>(capacity: 1);
        var lease = pool.New();
        var copy = lease;
        lease.Dispose();

        using var next = pool.New(); // the same slot, a new generation
        Assert.Throws<InvalidOperationException>(() => copy.Dispose());
        Assert.Equal(1, pool.InUse);
        Assert.True(next.IsAllocated);
    }

    [Fact]
    public void Default_And_Disposed_Pools_Report_Nothing_And_Refuse_New()
    {
        var pool = new Pool<int>(capacity: 2);
        var copy = pool;
        pool.Dispose();
        pool.Dispose();
        copy.Dispose();
        Assert.False(pool.IsAllocated);
        Assert.False(copy.IsAllocated);
        Assert.Equal(0, pool.Capacity);
        Assert.Throws<ObjectDisposedException>(() => pool.TryNew(out _));
        Assert.Throws<ObjectDisposedException>(() => copy.TryNew(out _));

        var lease = default(Lease<int>);
        Assert.False(lease.IsAllocated);
        Assert.True(lease.Span.IsEmpty);
        Assert.True(lease.Memory.IsEmpty);
        Assert.Throws<InvalidOperationException>(() => lease.Value);
        lease.Dispose();
    }

    [Fact]
    public void A_Lease_Returned_After_Its_Pool_Is_Disposed_Is_Dropped()
    {
        var pool = new Pool<int>(capacity: 1);
        var lease = pool.New();
        pool.Dispose(); // guards are off in this assembly
        lease.Dispose();
        Assert.False(lease.IsAllocated);
    }

    [Fact]
    public void Invalid_Sizes_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Pool<int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Pool<int>(1, slotLength: 0));
    }

    [Fact]
    public void New_And_Dispose_Make_No_GC_Allocations_After_Warm_Up()
    {
        using var pool = new Pool<int>(capacity: 16, slotLength: 64);
        Cycle(pool);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1000; i++)
        {
            Cycle(pool);
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());

        static void Cycle(Pool<int> pool)
        {
            using var a = pool.New();
            using var b = pool.New();
            a.Span.Fill(1);
            b[3] = a[2];
        }
    }

    [Fact]
    public void A_Full_Pool_Cycles_Without_GC_Allocations_After_Warm_Up()
    {
        // More leases out at once than ArrayPool<T>.Shared would keep per core: the private pool keeps them all.
        const int Capacity = 512;
        using var pool = new Pool<byte>(capacity: Capacity, slotLength: 240);
        var leases = new Lease<byte>[Capacity];
        Cycle(pool, leases);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 20; i++)
        {
            Cycle(pool, leases);
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());

        static void Cycle(Pool<byte> pool, Lease<byte>[] leases)
        {
            for (var i = 0; i < leases.Length; i++)
            {
                leases[i] = pool.New();
            }

            for (var i = 0; i < leases.Length; i++)
            {
                leases[i].Dispose();
            }
        }
    }

    [Fact]
    public void Rent_And_Return_By_Token_Take_And_Give_Back_A_Zeroed_Buffer()
    {
        using var pool = new Pool<int>(capacity: 2, slotLength: 8);
        var span = pool.Rent(5, out var token);
        Assert.Equal(5, span.Length);
        Assert.All(span.ToArray(), x => Assert.Equal(0, x));
        span.Fill(9);
        Assert.Equal(1, pool.InUse);
        pool.Return(token);
        Assert.Equal(0, pool.InUse);

        var again = pool.Rent(8, out var second);
        Assert.All(again.ToArray(), x => Assert.Equal(0, x));
        pool.Return(second);
        pool.Return(default);                                    // the default token returns nothing
        Assert.Equal(0, pool.InUse);
    }

    [Fact]
    public void Returning_A_Token_Twice_Throws_And_Bad_Lengths_Are_Refused()
    {
        using var pool = new Pool<int>(capacity: 1, slotLength: 4);
        pool.Rent(4, out var token);
        Assert.Throws<InvalidOperationException>(() => pool.Rent(1, out _));
        pool.Return(token);
        Assert.Throws<InvalidOperationException>(() => pool.Return(token));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Rent(5, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Rent(-1, out _));
    }

    [Fact]
    public void Generic_Callers_Rent_Through_IBufferPool()
    {
        static int Fill<TPool>(ref TPool pool, int length)
            where TPool : struct, IBufferPool<byte>
        {
            var span = pool.Rent(length, out var token);
            try
            {
                span.Fill(2);
                return span.Length + pool.InUse;
            }
            finally
            {
                pool.Return(token);
            }
        }

        var pool = new Pool<byte>(capacity: 1, slotLength: 16);
        try
        {
            Assert.Equal(11, Fill(ref pool, 10));
            Assert.Equal(0, pool.InUse);
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public void Rent_And_Return_Make_No_GC_Allocations_After_Warm_Up()
    {
        using var pool = new Pool<byte>(capacity: 4, slotLength: 64);
        var warm = pool.Rent(64, out var warmToken);
        warm.Clear();
        pool.Return(warmToken);

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++)
        {
            var span = pool.Rent(32, out var token);
            span[0] = 1;
            pool.Return(token);
        }

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        Assert.Equal(0, pool.InUse);
    }

    private static Lease<int> NewFrom(Pool<int> pool) => pool.New();

    private struct Point
    {
        public int X;
        public int Y;
    }
}
