// Pattern #5, Option::take / mem::replace: 'take' moves a value out of a field and leaves the field empty, in one step.
// Assigning to an owned field drops what it held.
using System;
using KeenSharp;

namespace Keen.Samples;

public class Connection
{
    private Lease<byte> _buffer;        // owned: Connection's compiler-written Dispose returns it to its pool

    // 'in': the connection borrows the pool. A by-value owned parameter would take ownership of it.
    public Connection(in Pool<byte> pool) => _buffer = pool.New();

    public bool HasBuffer => _buffer.IsAllocated;

    // Moves the buffer to the caller; the field is empty afterwards.
    public Lease<byte> TakeBuffer() => take _buffer;

    // Overwrites the field: the old buffer (if any) goes back to its pool.
    public void Refill(in Pool<byte> pool) => _buffer = pool.New();
}

public static class TakeSample
{
    public static void Run()
    {
        Console.WriteLine("#5 take: move out of a field, leaving it empty");
        var pool = new Pool<byte>(capacity: 3, slotLength: 16);  // a refill takes the new buffer before the old one drops
        {
            var connection = new Connection(in pool);
            var buffer = connection.TakeBuffer();
            Console.WriteLine($"  after take: connection has a buffer: {connection.HasBuffer}, leases out: {pool.InUse}");

            connection.Refill(in pool);
            connection.Refill(in pool);
            Console.WriteLine($"  after two refills: connection has a buffer: {connection.HasBuffer}, leases out: {pool.InUse}");
        }

        Console.WriteLine($"  after the scope: leases out: {pool.InUse}");
    }
}
