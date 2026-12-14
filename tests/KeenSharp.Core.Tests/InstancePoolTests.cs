using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace KeenSharp.Core.Tests;

/// <summary>
/// <see cref="InstancePool{T}"/>: a pool of individually owned objects, the lowering target of <c>new(pool) C(...)</c>.
/// <see cref="Message"/> is shaped as the Keen# compiler writes a pooled class: a blank constructor, the pool home, and a
/// drop that runs its cleanup and then returns the object.
/// </summary>
public class InstancePoolTests
{
    private sealed class Message : IPoolObject<Message>, IDisposable
    {
        public static int Created;

        public int Id;
        public int Cleanups;
        private object? _home;

        private Message()
        {
        }

        object? IPoolObject<Message>.PoolHome
        {
            get => _home;
            set => _home = value;
        }

        public static Message CreateForPool()
        {
            System.Threading.Interlocked.Increment(ref Created);
            return new Message();
        }

        public static Message New(ref InstancePool<Message> pool, int id)
        {
            var message = pool.NewObject();
            message.Id = id;
            return message;
        }

        public void Dispose()
        {
            Cleanups++;
            InstancePool<Message>.ReturnToPool(this);
        }
    }

    [Fact]
    public void A_Dropped_Object_Goes_Back_And_Is_Handed_Out_Again()
    {
        var pool = new InstancePool<Message>(capacity: 4);
        try
        {
            var first = Message.New(ref pool, 1);
            Assert.Equal(0, pool.Idle);
            first.Dispose();
            Assert.Equal(1, pool.Idle);
            Assert.Equal(1, first.Cleanups);                 // the cleanup ran before the return

            var second = Message.New(ref pool, 2);
            Assert.Same(first, second);
            Assert.Equal(2, second.Id);
            second.Dispose();
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public void Dropping_Twice_Returns_Once()
    {
        var pool = new InstancePool<Message>(capacity: 4);
        try
        {
            var message = Message.New(ref pool, 1);
            message.Dispose();
            message.Dispose();                                // the home is cleared by the first return
            Assert.Equal(1, pool.Idle);
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public void An_Object_Not_From_A_Pool_Is_Left_Alone()
    {
        var message = Message.CreateForPool();
        InstancePool<Message>.ReturnToPool(message);
        Assert.Null(((IPoolObject<Message>)message).PoolHome);
    }

    [Fact]
    public void The_Pool_Keeps_At_Most_Its_Capacity_And_A_Disposed_Pool_Keeps_Nothing()
    {
        var pool = new InstancePool<Message>(capacity: 2);
        var out1 = Message.New(ref pool, 1);
        var out2 = Message.New(ref pool, 2);
        var out3 = Message.New(ref pool, 3);
        out1.Dispose();
        out2.Dispose();
        out3.Dispose();
        Assert.Equal(2, pool.Idle);

        var late = Message.New(ref pool, 4);
        pool.Dispose();
        late.Dispose();                                       // its pool is gone: left to the GC
        Assert.False(pool.IsAllocated);
        Assert.Throws<ObjectDisposedException>(() => pool.NewObject());
    }

    [Fact]
    public void Take_And_Drop_Make_No_GC_Allocations_After_Warm_Up()
    {
        var pool = new InstancePool<Message>(capacity: 8);
        try
        {
            Message.New(ref pool, 0).Dispose();
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 100; i++)
            {
                Message.New(ref pool, i).Dispose();
            }

            Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public async Task Shared_Is_Thread_Safe_And_Objects_May_Be_Dropped_On_Another_Thread()
    {
        const int Threads = 8;
        const int PerThread = 2000;
        var handedOff = new BlockingCollection<Message>(boundedCapacity: 64);
        var live = new ConcurrentDictionary<Message, int>(ReferenceEqualityComparer.Instance);
        var errors = 0;

        var producers = new Task[Threads];
        for (var t = 0; t < Threads; t++)
        {
            var thread = t;
            producers[t] = Task.Run(() =>
            {
                for (var i = 0; i < PerThread; i++)
                {
                    var message = Message.New(ref InstancePool<Message>.Shared, (thread * PerThread) + i);
                    if (!live.TryAdd(message, 0))
                    {
                        System.Threading.Interlocked.Increment(ref errors);   // handed out twice while in use
                    }

                    if (i % 2 == 0)
                    {
                        live.TryRemove(message, out _);
                        message.Dispose();
                    }
                    else
                    {
                        handedOff.Add(message);                                // dropped by the consumer thread
                    }
                }
            });
        }

        var consumer = Task.Run(() =>
        {
            foreach (var message in handedOff.GetConsumingEnumerable())
            {
                live.TryRemove(message, out _);
                message.Dispose();
            }
        });

        await Task.WhenAll(producers);
        handedOff.CompleteAdding();
        await consumer;
        Assert.Equal(0, errors);
        Assert.Empty(live);
        Assert.True(InstancePool<Message>.Shared.Idle >= 0);
    }

    [Fact]
    public void Disposing_Shared_Does_Nothing()
    {
        InstancePool<Message>.Shared.Dispose();
        Assert.True(InstancePool<Message>.Shared.IsAllocated);
        Message.New(ref InstancePool<Message>.Shared, 1).Dispose();
    }

    [Fact]
    public void Generic_Callers_Take_Through_IInstancePool()
    {
        static Message Make<TPool>(ref TPool pool, int id)
            where TPool : struct, IInstancePool<Message>
        {
            var message = pool.NewObject();
            message.Id = id;
            return message;
        }

        var pool = new InstancePool<Message>();
        try
        {
            var made = new List<Message> { Make(ref pool, 1), Make(ref InstancePool<Message>.Shared, 2) };
            Assert.Equal([1, 2], made.ConvertAll(m => m.Id));
            made.ForEach(m => m.Dispose());
            Assert.Equal(1, pool.Idle);
        }
        finally
        {
            pool.Dispose();
        }
    }
}
