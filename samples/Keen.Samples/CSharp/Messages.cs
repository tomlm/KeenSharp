// The pooled messages in idiomatic C#: a hand-written pool with Rent and Return, and a body rented from ArrayPool. It
// allocates nothing after warm-up, but every path has to return what it rented: the try/finally around the local
// message, the 'first = null!' after handing one to the outbox (or a later Return would hand it out twice), the outbox
// returning each message it delivers, and Return giving the body back before the object. Nothing stops using a message
// after returning it. Compare Keen/Messages.ks.
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Keen.Samples.CSharp;

public sealed class Message
{
    public int Id;
    public byte[]? Body;
    public int Length;
}

public static class MessagePool
{
    private static readonly ConcurrentBag<Message> s_items = new();
    private static int s_bodiesOut;

    public static int Idle => s_items.Count;

    public static int BodiesOut => s_bodiesOut;

    public static Message Rent(int id, int length)
    {
        if (!s_items.TryTake(out var message))
        {
            message = new Message();
        }

        message.Id = id;
        message.Body = ArrayPool<byte>.Shared.Rent(length);
        message.Length = length;
        s_bodiesOut++;
        return message;
    }

    public static void Return(Message message)
    {
        if (message.Body is { } body)
        {
            ArrayPool<byte>.Shared.Return(body);
            message.Body = null;
            s_bodiesOut--;
        }

        s_items.Add(message);
    }
}

public sealed class Outbox
{
    private readonly Stack<Message> _items = new(capacity: 4);

    public void Send(Message message) => _items.Push(message);

    public int Deliver()
    {
        var total = 0;
        while (_items.TryPop(out var message))
        {
            total += message.Id;
            MessagePool.Return(message);           // the outbox owns them: it has to return each one
        }

        return total;
    }
}

public static class MessageSample
{
    public static void Run()
    {
        Console.WriteLine("Pooled objects: rented and returned by hand, on every path");
        var outbox = new Outbox();
        var first = MessagePool.Rent(1, 64);
        outbox.Send(first);
        first = null!;                             // the outbox returns it now; clear ours so no one returns it twice
        Console.WriteLine($"  sent 1: idle in the pool: {MessagePool.Idle}, bodies out: {MessagePool.BodiesOut}");
        var local = MessagePool.Rent(2, 16);
        try
        {
            Console.WriteLine($"  message {local.Id} has a {local.Length}-byte body");
        }
        finally
        {
            MessagePool.Return(local);
        }

        Console.WriteLine($"  after the block: idle in the pool: {MessagePool.Idle}, bodies out: {MessagePool.BodiesOut}");
        var reused = MessagePool.Rent(3, 32);
        outbox.Send(reused);
        Console.WriteLine($"  sent 3: idle in the pool: {MessagePool.Idle}");
        Console.WriteLine($"  delivered ids {outbox.Deliver()}: idle in the pool: {MessagePool.Idle}, bodies out: {MessagePool.BodiesOut}");
    }
}
