using System.Threading.Tasks;
using KeenSharp.Compiler.Tests.Infrastructure;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// The debug check on arena objects (<see cref="KeenCompileOptions.ArenaChecks"/>, KeenSharpArenaChecks): each object
/// records its arena's generation when it is handed out, and a member access through a reference to it after the arena
/// was reset or disposed throws <see cref="StaleArenaObjectException"/>. Without the option the lowered code has no
/// field, header or check.
/// </summary>
public class ArenaCheckTests
{
    private const string Managed = """
        using System;
        using KeenSharp;

        class Node
        {
            public int Value;
            Node? next;

            public Node(int value, Node? next) { Value = value; this.next = next; }

            public int Sum() => next is null ? Value : Value + next.Sum();
        }

        static class T
        {
            static Node? s_kept;

            public static string AfterReset()
            {
                using Arena scratch = new();
                var node = new(scratch) Node(1, null);
                var before = node.Sum();
                scratch.Reset();                                // nothing checks this statically yet
                try
                {
                    return before + " " + node.Sum();
                }
                catch (StaleArenaObjectException e)
                {
                    return before + " " + e.Message;
                }
            }

            public static string AfterDispose()
            {
                {
                    using new Arena();
                    s_kept = new Node(2, new Node(3, null));       // PAT032 reports this; the check catches it at run time
                }

                try
                {
                    return s_kept!.Value.ToString();
                }
                catch (StaleArenaObjectException e)
                {
                    return e.TypeName;
                }
            }

            public static int Fresh()
            {
                using Arena scratch = new();
                var total = 0;
                for (var i = 0; i < 3; i++)
                {
                    var node = new(scratch) Node(i, new(scratch) Node(1, null));
                    total += node.Sum();
                    scratch.Reset();
                }

                return total + new Node(5, null).Sum();          // a heap object is never stale
            }
        }
        """;

    private const string Native = """
        using System;
        using KeenSharp;
        using KeenSharp.Native;

        class Node
        {
            public int Value;
            Node? next;

            public Node(int value, Node? next) { Value = value; this.next = next; }

            public int Sum() => next is null ? Value : Value + next.Sum();
        }

        static class T
        {
            public static string AfterReset()
            {
                using NativeArena scratch = new();
                var node = new(scratch) Node(1, new(scratch) Node(2, null));
                var before = node.Sum();
                scratch.Reset();
                try
                {
                    return before + " " + node.Sum();
                }
                catch (StaleArenaObjectException e)
                {
                    return before + " " + e.TypeName;
                }
            }

            public static int Fresh()
            {
                using NativeArena scratch = new();
                var total = 0;
                for (var i = 0; i < 3; i++)
                {
                    var node = new(scratch) Node(i, new(scratch) Node(1, null));
                    total += node.Sum();
                    scratch.Reset();
                }

                return total;
            }
        }
        """;

    [Fact]
    public void A_Managed_Arena_Object_Used_After_A_Reset_Throws()
    {
        var built = Keen.Build(Managed, arenaChecks: true);
        var result = (string)Keen.Run(built, "T", "AfterReset")!;
        Assert.StartsWith("1 This Node came from an arena that has been reset or disposed since: it was allocated in generation ", result);
        Assert.Contains("copy what must live longer to the heap with new(heap)", result);
    }

    [Fact]
    public void A_Managed_Arena_Object_Used_After_Its_Block_Throws()
    {
        var built = Keen.Build(Managed, arenaChecks: true);
        Assert.Equal("Node", Keen.Run(built, "T", "AfterDispose"));
    }

    [Fact]
    public void Live_Objects_Pass_The_Check()
    {
        Assert.Equal(11, Keen.Run(Keen.Build(Managed, arenaChecks: true), "T", "Fresh"));
        Assert.Equal(6, Keen.Run(Keen.Build(Native, arenaChecks: true), "T", "Fresh"));
    }

    [Fact]
    public void A_Native_Arena_Object_Used_After_A_Reset_Throws()
    {
        var built = Keen.Build(Native, arenaChecks: true);
        Assert.Equal("3 Node", Keen.Run(built, "T", "AfterReset"));
        Assert.Contains("global::KeenSharp.Native.Allocator.NewWithGeneration<global::Node, __TKeenAlloc>(ref __keenAlloc)", built.Text);
        Assert.Contains("global::Node.__KeenLive(next)->Sum()", built.Text);
    }

    [Fact]
    public async Task The_Checked_Code_Is_Clean_Under_Patina()
    {
        var managed = await Keen.PatinaAsync(Keen.Build(Managed, arenaChecks: true));
        Assert.Equal("PAT032", Assert.Single(managed).Id);   // the deliberate escape in AfterDispose
        Assert.Empty(await Keen.PatinaAsync(Keen.Build(Native, arenaChecks: true)));
    }

    [Fact]
    public void Without_The_Option_There_Is_No_Field_Header_Or_Check()
    {
        foreach (var source in new[] { Managed, Native })
        {
            var built = Keen.Build(source, arenaChecks: false);
            Assert.DoesNotContain("__keenGeneration", built.Text);
            Assert.DoesNotContain("__KeenLive", built.Text);
            Assert.DoesNotContain("__KeenStamp", built.Text);
            Assert.DoesNotContain("NewWithGeneration", built.Text);
        }

        var managed = Keen.Build(Managed, arenaChecks: false);
        Assert.Equal("1 1", Keen.Run(managed, "T", "AfterReset"));   // no check: the stale object still reads its old fields
    }
}
