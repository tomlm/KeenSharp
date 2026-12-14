// InstancePool<T>: a pool of objects that are each owned. 'new(InstancePool<Message>.Shared) Message(...)' takes an
// object from the process-wide, thread-safe pool and runs the constructor on it. The message is then an ordinary owned
// value: it moves into the outbox with 'move', and when its last owner drops it, its own cleanup runs (its body goes
// back to Pools.Bodies) and the object goes back to the pool for the next 'new'. There is no Get/Return pair to
// balance, no try/finally, and no 'message = null' after handing one off.
using System;
using KeenSharp;

namespace Keen.Samples;

public class Message
{
    private byte[] _body;               // owned: back to Pools.Bodies when the message drops, before the object goes back
    private int _id;

    public Message(int id, int length)
    {
        _body = new(Pools.Bodies) byte[length];
        _id = id;
    }

    public int Id => _id;

    public int Length => _body.Length;
}

/// <summary>Owns the messages sent to it until it delivers them.</summary>
public class Outbox
{
    private Message?[] _items;          // an owned array of owned messages
    private int _count;

    public Outbox(int capacity) => _items = new Message?[capacity];

    public void Send(Message message) => _items[_count++] = move message;

    public int Deliver()
    {
        var total = 0;
        while (_count > 0)
        {
            var message = take _items[--_count];
            total += message!.Id;
        }                               // each message drops after delivery: back to the pool

        return total;
    }
}

public static class MessageSample
{
    public static void Run()
    {
        Console.WriteLine("Pooled objects: each is owned, moves anywhere, and goes back to the pool when it drops");
        var outbox = new Outbox(capacity: 4);
        var first = new(InstancePool<Message>.Shared) Message(1, 64);
        outbox.Send(move first);                                    // the outbox owns it now
        Console.WriteLine($"  sent 1: idle in the pool: {InstancePool<Message>.Shared.Idle}, bodies out: {Pools.Bodies.InUse}");
        {
            var local = new(InstancePool<Message>.Shared) Message(2, 16);
            Console.WriteLine($"  message {local.Id} has a {local.Length}-byte body");
        }                                                           // 'local' drops: its body, then the object, go back

        Console.WriteLine($"  after the block: idle in the pool: {InstancePool<Message>.Shared.Idle}, bodies out: {Pools.Bodies.InUse}");
        var reused = new(InstancePool<Message>.Shared) Message(3, 32);   // the object 'local' had, constructed again
        outbox.Send(move reused);
        Console.WriteLine($"  sent 3: idle in the pool: {InstancePool<Message>.Shared.Idle}");
        Console.WriteLine($"  delivered ids {outbox.Deliver()}: idle in the pool: {InstancePool<Message>.Shared.Idle}, bodies out: {Pools.Bodies.InUse}");
    }
}
