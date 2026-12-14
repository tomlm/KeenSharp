using System;

namespace KeenSharp.Core.Tests;

/// <summary>
/// <see cref="Arena.NewObject{T}"/>: the managed arena serving classes, the lowering target of <c>new(arena) C(...)</c>
/// for an owned <c>.ks</c> class. Each class has its own internal object arena inside the one <see cref="Arena"/>.
/// </summary>
public class ArenaObjectTests
{
    private sealed class Node : IArenaObject<Node>
    {
        public static int Created;

        public Node? Left;
        public Node? Right;

        private Node()
        {
        }

        public static Node CreateForArena()
        {
            Created++;
            return new Node();
        }

        public Node Init(Node? left, Node? right)
        {
            Left = left;
            Right = right;
            return this;
        }
    }

    private sealed class Leaf : IArenaObject<Leaf>
    {
        public int Value;

        public static Leaf CreateForArena() => new();
    }

    [Fact]
    public void NewObject_Hands_Out_Distinct_Objects_And_Reset_Reuses_Them_In_Order()
    {
        using var arena = new Arena();
        var first = new Node[100];
        for (var i = 0; i < first.Length; i++)
        {
            first[i] = arena.NewObject<Node>();
        }

        Assert.Equal(first.Length, new System.Collections.Generic.HashSet<Node>(first).Count);
        arena.Reset();
        for (var i = 0; i < first.Length; i++)
        {
            Assert.Same(first[i], arena.NewObject<Node>());
        }

        Assert.DoesNotContain(arena.NewObject<Node>(), first);
    }

    [Fact]
    public void Each_Class_Has_Its_Own_List_And_Values_Share_The_Arena()
    {
        using var arena = new Arena(chunkSize: 64);
        var node = arena.NewObject<Node>();
        var leaf = arena.NewObject<Leaf>();
        ref var number = ref arena.New<long>();
        number = 7;
        leaf.Value = 3;
        arena.Reset();
        Assert.Same(leaf, arena.NewObject<Leaf>());
        Assert.Same(node, arena.NewObject<Node>());
        Assert.Equal(0, arena.New<long>());
    }

    [Fact]
    public void Arenas_Do_Not_Share_Objects()
    {
        using var a = new Arena();
        using var b = new Arena();
        Assert.NotSame(a.NewObject<Leaf>(), b.NewObject<Leaf>());
    }

    [Fact]
    public void Build_And_Reset_Cycles_Allocate_Nothing_After_Warmup()
    {
        var arena = new Arena();
        try
        {
            static Node Build(ref Arena arena, int depth)
                => depth > 0
                    ? arena.NewObject<Node>().Init(Build(ref arena, depth - 1), Build(ref arena, depth - 1))
                    : arena.NewObject<Node>().Init(null, null);

            static int Check(Node node) => node.Left is null ? 1 : 1 + Check(node.Left) + Check(node.Right!);

            var created = Node.Created;
            Assert.Equal(1023, Check(Build(ref arena, 9)));
            arena.Reset();
            Assert.Equal(1023, Check(Build(ref arena, 9)));
            arena.Reset();

            var total = 0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 20; i++)
            {
                total += Check(Build(ref arena, 9));
                arena.Reset();
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(20 * 1023, total);
            Assert.Equal(1023, Node.Created - created);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Generic_Callers_Allocate_Through_IArena()
    {
        static Leaf Make<TArena>(ref TArena arena, int value)
            where TArena : struct, IArena
        {
            var leaf = arena.NewObject<Leaf>();
            leaf.Value = value;
            arena.New<int>() = value;
            return leaf;
        }

        var arena = new Arena();
        try
        {
            Assert.Equal(5, Make(ref arena, 5).Value);
            Assert.Equal(8, arena.Allocated);
        }
        finally
        {
            arena.Dispose();
        }
    }

    // A mixed object graph, as a JSON document is: three node classes and unmanaged values in one arena, all freed by one
    // Reset and all reused after it.
    private sealed class JsonObject : IArenaObject<JsonObject>
    {
        public JsonMember? First;

        public static JsonObject CreateForArena() => new();
    }

    private sealed class JsonMember : IArenaObject<JsonMember>
    {
        public string Name = "";
        public JsonNumber? Value;
        public JsonMember? Next;

        public static JsonMember CreateForArena() => new();
    }

    private sealed class JsonNumber : IArenaObject<JsonNumber>
    {
        public double Value;

        public static JsonNumber CreateForArena() => new();
    }

    [Fact]
    public void One_Arena_Serves_Several_Classes_And_Values_And_One_Reset_Frees_Them_All()
    {
        static JsonObject Build(ref Arena arena, int members)
        {
            var obj = arena.NewObject<JsonObject>();
            obj.First = null;
            for (var i = members - 1; i >= 0; i--)
            {
                var number = arena.NewObject<JsonNumber>();
                number.Value = i;
                var member = arena.NewObject<JsonMember>();
                member.Name = "m";
                member.Value = number;
                member.Next = obj.First;
                obj.First = member;
            }

            var digits = arena.NewArray<byte>(members);
            digits.Fill(1);
            return obj;
        }

        static double Sum(JsonObject obj)
        {
            var sum = 0.0;
            for (var member = obj.First; member is not null; member = member.Next)
            {
                sum += member.Value!.Value;
            }

            return sum;
        }

        var arena = new Arena();
        try
        {
            var first = Build(ref arena, 10);
            Assert.Equal(45, Sum(first));
            var firstMember = first.First;
            Assert.True(arena.Allocated > 0);

            arena.Reset();
            Assert.Equal(0, arena.Allocated);
            var second = Build(ref arena, 10);
            Assert.Same(first, second);                 // every class's objects come back after one Reset
            Assert.Same(firstMember, second.First);
            Assert.Equal(45, Sum(second));
            arena.Reset();

            var total = 0.0;
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 10; i++)
            {
                total += Sum(Build(ref arena, 10));
                arena.Reset();
            }

            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(450, total);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Disposed_Or_Default_Arena_Throws()
    {
        var arena = new Arena();
        arena.NewObject<Leaf>();
        arena.Dispose();
        Assert.Throws<ObjectDisposedException>(() => arena.NewObject<Leaf>());
        Assert.Throws<ObjectDisposedException>(() => default(Arena).NewObject<Leaf>());
    }
}
