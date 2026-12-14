using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace KeenSharp.Native.Tests;

public class NativeMemoryManagerTests
{
    private static readonly byte[] s_data = BuildData(1000);

    [Fact]
    public async Task Stream_ReadAsync_Fills_A_Pool_Slot_Through_The_Bridge()
    {
        using var pool = new NativePool<byte>(capacity: 2, slotLength: 256);
        using var lease = pool.New();
        using var manager = NativeMemoryManager<byte>.Create();
        manager.Retarget(lease);

        using var stream = new MemoryStream(s_data);
        var read = await stream.ReadAsync(manager.Memory);

        Assert.Equal(256, read);
        Assert.Equal(s_data.AsSpan(0, 256).ToArray(), lease.Span.ToArray());
    }

    [Fact]
    public async Task Stream_ReadAsync_Fills_A_NativeHeap_Block()
    {
        // await can't appear in an unsafe context, so the pointer work is in the helpers.
        using var manager = CreateOverHeapBlock(100);
        try
        {
            using var stream = new MemoryStream(s_data);
            stream.Position = 10;
            Assert.Equal(100, await stream.ReadAsync(manager.Memory));
            Assert.Equal(s_data.AsSpan(10, 100).ToArray(), manager.Memory.ToArray());
        }
        finally
        {
            FreeHeapBlock(manager);
        }
    }

    private static unsafe NativeMemoryManager<byte> CreateOverHeapBlock(int length)
    {
        var heap = new NativeHeap();
        return NativeMemoryManager<byte>.Create((byte*)heap.Allocate((nuint)length, 16), length);
    }

    private static unsafe void FreeHeapBlock(NativeMemoryManager<byte> manager)
    {
        using var handle = manager.Pin();
        var block = handle.Pointer;
        handle.Dispose();
        manager.Clear();
        new NativeHeap().Free(block);
    }

    [Fact]
    public unsafe void Pin_Returns_The_Native_Address_And_Counts_Pins()
    {
        var heap = new NativeHeap();
        var p = (int*)heap.Allocate(16 * sizeof(int), 16);
        try
        {
            using var manager = NativeMemoryManager<int>.Create(p, 16);
            Assert.Equal(16, manager.Memory.Length);

            using (var handle = manager.Memory.Slice(4).Pin())
            {
                Assert.True(handle.Pointer == p + 4);
                Assert.True(manager.IsPinned);
                Assert.Throws<InvalidOperationException>(() => manager.Retarget(p, 1));
                Assert.Throws<InvalidOperationException>(() => manager.Clear());
            }

            Assert.False(manager.IsPinned);
            using (var handle = manager.Pin(16))
            {
                Assert.True(handle.Pointer == p + 16);
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => manager.Pin(17));
            Assert.Throws<ArgumentOutOfRangeException>(() => manager.Pin(-1));
            Assert.True(manager.Memory.Span == new Span<int>(p, 16));
        }
        finally
        {
            heap.Free(p);
        }
    }

    [Fact]
    public unsafe void Retarget_Validates_And_Clear_Empties()
    {
        using var manager = NativeMemoryManager<byte>.Create();
        Assert.Equal(0, manager.Length);
        Assert.True(manager.Memory.IsEmpty);
        Assert.Throws<ArgumentNullException>(() => manager.Retarget(null, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => { byte b = 0; manager.Retarget(&b, -1); });

        byte local = 7;
        manager.Retarget(&local, 1);
        Assert.Equal(7, manager.Memory.Span[0]);
        Assert.False(MemoryMarshal.TryGetArray<byte>(manager.Memory, out _)); // native memory has no array
        manager.Clear();
        Assert.True(manager.Memory.IsEmpty);
    }

    [Fact]
    public void Reuse_After_Creation_Makes_No_GC_Allocations()
    {
        using var pool = new NativePool<byte>(capacity: 2, slotLength: 64);
        using var manager = NativeMemoryManager<byte>.Create();
        using var stream = new MemoryStream(s_data);
        Cycle(pool, manager, stream);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var total = 0;
        for (var i = 0; i < 1000; i++)
        {
            total += Cycle(pool, manager, stream);
        }

        var after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(1000 * 64, total);
        Assert.Equal(before, after);

        // No asserts in here: xUnit's Assert.Equal allocates.
        static unsafe int Cycle(NativePool<byte> pool, NativeMemoryManager<byte> manager, MemoryStream stream)
        {
            using var lease = pool.New();
            manager.Retarget(lease);
            stream.Position = 0;

            // A MemoryStream completes synchronously, so the ValueTask holds the result and allocates nothing.
            var pending = stream.ReadAsync(manager.Memory);
            var read = pending.IsCompletedSuccessfully ? pending.Result : -1;

            using (var handle = manager.Memory.Pin())
            {
                if (handle.Pointer == null)
                {
                    read = -1;
                }
            }

            manager.Clear();
            return read;
        }
    }

    private static byte[] BuildData(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)(i * 31 + 7);
        }

        return data;
    }
}
