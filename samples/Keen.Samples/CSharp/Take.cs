// Pattern #5 in idiomatic C#: moving a value out of a field is two steps, read it and clear it, and overwriting a field
// means disposing the old value first. Forget the clear and the connection returns a buffer the caller also returns;
// forget the Dispose and the old buffer never goes back to the pool. Compare Keen/Take.ks, where 'take' and the
// compiler-written field drops do both.
using System;
using KeenSharp;

namespace Keen.Samples.CSharp;

public sealed class Connection : IDisposable
{
    private Lease<byte> _buffer;

    public Connection(Pool<byte> pool) => _buffer = pool.New();

    public bool HasBuffer => _buffer.IsAllocated;

    // The caller owns the returned buffer and must dispose it.
    public Lease<byte> TakeBuffer()
    {
        var buffer = _buffer;
        _buffer = default;          // clear ours, or Dispose returns it a second time
        return buffer;
    }

    public void Refill(Pool<byte> pool)
    {
        var next = pool.New();      // rent before returning, as the Keen# version does
        _buffer.Dispose();
        _buffer = next;
    }

    public void Dispose()
    {
        _buffer.Dispose();
        _buffer = default;
    }
}

public static class TakeSample
{
    public static void Run()
    {
        Console.WriteLine("#5 take: move out of a field, leaving it empty");
        using var pool = new Pool<byte>(capacity: 3, slotLength: 16);
        {
            using var connection = new Connection(pool);
            using var buffer = connection.TakeBuffer();
            Console.WriteLine($"  after take: connection has a buffer: {connection.HasBuffer}, leases out: {pool.InUse}");

            connection.Refill(pool);
            connection.Refill(pool);
            Console.WriteLine($"  after two refills: connection has a buffer: {connection.HasBuffer}, leases out: {pool.InUse}");
        }

        Console.WriteLine($"  after the scope: leases out: {pool.InUse}");
    }
}
