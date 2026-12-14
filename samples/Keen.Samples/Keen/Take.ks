// Pattern #5, Option::take / mem::replace: 'take' moves a value out of a field and leaves the field empty, in one step.
// Assigning to an owned field drops what it held.
//
// The buffers are plain 'byte[]' written with 'new': the pool in Run serves them. 'new(pool) byte[16]' allocates from
// an allocator this scope borrows rather than owns, so the buffer can outlive the connection that made it (TakeBuffer
// hands one out); it goes back to the pool when its owner drops it, wherever that is.
using System;
using KeenSharp;

namespace Keen.Samples;

public class Connection
{
    public const int BufferSize = 16;

    private byte[] _buffer;             // owned: Connection's compiler-written Dispose returns it to its pool

    // 'in': the connection borrows the pool. A by-value owned parameter would take ownership of it.
    public Connection(in Pool<byte> pool) => _buffer = new(pool) byte[BufferSize];

    public bool HasBuffer => _buffer.Length > 0;

    // Moves the buffer to the caller; the field is empty afterwards.
    public byte[] TakeBuffer() => take _buffer;

    // Overwrites the field: the new buffer is allocated first, then the old one (if any) goes back to its pool.
    public void Refill(in Pool<byte> pool) => _buffer = new(pool) byte[BufferSize];
}

public static class TakeSample
{
    public static void Run()
    {
        Console.WriteLine("#5 take: move out of a field, leaving it empty");
        using Pool<byte> pool = new(capacity: 3, slotLength: Connection.BufferSize);   // named, to report InUse
        {
            var connection = new Connection(in pool);
            var buffer = connection.TakeBuffer();
            Console.WriteLine($"  after take: connection has a buffer: {connection.HasBuffer}, leases out: {pool.InUse}");

            connection.Refill(in pool);
            connection.Refill(in pool);
            Console.WriteLine($"  after two refills: connection has a buffer: {connection.HasBuffer}, leases out: {pool.InUse}");
        }                               // buffer, then connection, dropped: both buffers go back

        Console.WriteLine($"  after the scope: leases out: {pool.InUse}");
    }
}
