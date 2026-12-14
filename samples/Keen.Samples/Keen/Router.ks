// The Router/Frame example from design.md. The router's pool is a field, and each frame's buffer names it:
// 'new(_pool) byte[FrameSize]'. The buffer goes back to the pool when the frame drops, wherever the frame went, and the
// pool drops with the router, after the frames the router still holds. Nothing here has a hand-written Dispose, a
// try/finally, a double-return guard or a 'frame = default'.
//
// Two differences from design.md, both because of what milestone 2 covers:
//   - A frame's buffer is a 'byte[]' (an owned array from the pool) instead of a pooled 'Buffer' class, and Frame is a
//     struct: Pool<T> serves arrays, and an Arena serves only classes whose drop does nothing, while a frame's drop
//     returns its buffer. A struct holding an owned field is owned and move-only all the same, and 'new Frame(...)'
//     allocates nothing.
//   - Counting bytes uses a loop: struct closures for lambdas are milestone 3. The source is a Stream, not a socket.
using System;
using System.IO;
using KeenSharp;

namespace Keen.Samples;

public struct Frame
{
    private byte[] _data;                   // owned; returns to whichever allocator served it when the frame drops

    public Frame(byte[] data) => _data = move data;   // a by-value owned parameter takes ownership

    public Span<byte> Data => _data.AsSpan();

    public int Priority => _data[0];
}

/// <summary>A FIFO that owns every frame moved into it. Dropping it drops the frames still in it.</summary>
public class FrameQueue
{
    private Frame[] _items;                 // an owned array of owned frames
    private int _head;
    private int _count;

    public FrameQueue(int capacity) => _items = new Frame[capacity];

    public int Count => _count;

    public void Enqueue(Frame frame)
    {
        _items[(_head + _count) % _items.Length] = move frame;
        _count++;
    }

    public Frame Dequeue()
    {
        var frame = take _items[_head];     // the slot is empty afterwards
        _head = (_head + 1) % _items.Length;
        _count--;
        return frame;                       // an implicit move: 'frame' goes out of scope anyway
    }
}

public class Router
{
    public const int FrameSize = 16;

    private Pool<byte> _pool = new(capacity: 8, slotLength: FrameSize);   // owned: drops with the router, after its frames
    private FrameQueue _urgent = new(capacity: 8);                        // owns frames moved into it
    private int _logged;

    public Router()
    {
    }

    public int Urgent => _urgent.Count;

    public int Logged => _logged;

    // 'source' is a borrowed Stream: a disposable parameter borrows, so Pump doesn't drop it.
    public void Pump(Stream source, int threshold)
    {
        while (true)
        {
            var frame = new Frame(new(_pool) byte[FrameSize]);   // the bytes come from the router's pool
            if (source.Read(frame.Data) == 0)
            {
                break;                                      // frame dropped here: its buffer goes back
            }

            if (frame.Priority >= threshold)
            {
                _urgent.Enqueue(move frame);                // fine: the queue owns it now
                continue;
            }

            _logged += CountAtLeast(frame.Data, threshold);
        }                                                   // frame dropped here unless moved
    }

    /// <summary>Handles the urgent frames; each drops after its turn, returning its buffer.</summary>
    public int DrainUrgent()
    {
        var total = 0;
        while (_urgent.Count > 0)
        {
            var frame = _urgent.Dequeue();
            total += frame.Priority;
        }

        return total;
    }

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
}

public static class RouterSample
{
    public static void Run()
    {
        Console.WriteLine("Router/Frame: frames from the router's pool move into the queue; the rest drop where they are");
        var input = new byte[Router.FrameSize * 5];
        byte[] priorities = [1, 9, 3, 7, 5];
        for (var i = 0; i < priorities.Length; i++)
        {
            input[i * Router.FrameSize] = priorities[i];
        }

        var source = new MemoryStream(input.AsSpan().ToArray());   // created here, so owned: dropped at the end of Run
        var router = new Router();
        router.Pump(source, threshold: 5);
        Console.WriteLine($"  urgent: {router.Urgent}, logged bytes: {router.Logged}");
        Console.WriteLine($"  drained urgent priorities: {router.DrainUrgent()}, urgent left: {router.Urgent}");
    }                                                               // router dropped: its queue, then its pool
}
