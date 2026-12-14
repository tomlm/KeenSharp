// The Router/Frame example in idiomatic memory-efficient C#, as in design.md: ArrayPool, spans, a disposable struct and
// a pre-sized queue. It allocates nothing after warm-up, but its correctness is bookkeeping: the try/finally, the
// 'frame = default' after handing a frame to the queue, the double-return guard in Dispose, and the Router's Dispose
// draining the queue. Nothing stops 'var copy = frame;', which makes two structs return one array. Compare
// Keen/Router.ks, which has none of that bookkeeping.
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;

namespace Keen.Samples.CSharp;

public struct Frame : IDisposable
{
    public const int Size = 16;

    private byte[]? _buffer;
    private int _length;

    public static Frame Receive(Stream source)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(Size);
        var length = source.Read(buffer, 0, Size);
        return new Frame { _buffer = buffer, _length = length };
    }

    public readonly bool IsEmpty => _length == 0;

    public readonly ReadOnlySpan<byte> Data => _buffer.AsSpan(0, _length);

    public readonly int Priority => _buffer![0];

    public void Dispose()
    {
        if (_buffer is null)
        {
            return;                                 // guard against returning twice
        }

        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = null;
    }
}

public sealed class Router : IDisposable
{
    private readonly Queue<Frame> _urgent = new(capacity: 8);   // pre-sized: no growth allocations
    private int _logged;

    public int Urgent => _urgent.Count;

    public int Logged => _logged;

    public void Pump(Stream source, int threshold)
    {
        while (true)
        {
            var frame = Frame.Receive(source);     // no 'using': it might be handed off
            try
            {
                if (frame.IsEmpty)
                {
                    break;
                }

                if (frame.Priority >= threshold)
                {
                    _urgent.Enqueue(frame);         // the queue now holds a copy...
                    frame = default;                // ...so clear ours, or finally returns it twice
                    continue;
                }

                _logged += CountAtLeast(frame.Data, threshold);
            }
            finally
            {
                frame.Dispose();
            }
        }
    }

    public int DrainUrgent()
    {
        var total = 0;
        while (_urgent.TryDequeue(out var frame))
        {
            total += frame.Priority;
            frame.Dispose();
        }

        return total;
    }

    // A lambda capturing 'threshold' would allocate a closure and a delegate per call.
    private static int CountAtLeast(ReadOnlySpan<byte> data, int threshold)
    {
        var count = 0;
        foreach (var b in data)
        {
            if (b >= threshold)
            {
                count++;
            }
        }

        return count;
    }

    public void Dispose()
    {
        while (_urgent.TryDequeue(out var frame))
        {
            frame.Dispose();                        // return every buffer still queued
        }
    }
}

public static class RouterSample
{
    public static void Run()
    {
        Console.WriteLine("Router/Frame: frames from ArrayPool move into the queue; the rest are returned where they are");
        var input = new byte[Frame.Size * 5];
        byte[] priorities = [1, 9, 3, 7, 5];
        for (var i = 0; i < priorities.Length; i++)
        {
            input[i * Frame.Size] = priorities[i];
        }

        using var source = new MemoryStream(input);
        using var router = new Router();
        router.Pump(source, threshold: 5);
        Console.WriteLine($"  urgent: {router.Urgent}, logged bytes: {router.Logged}");
        Console.WriteLine($"  drained urgent priorities: {router.DrainUrgent()}, urgent left: {router.Urgent}");
    }
}
