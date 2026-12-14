namespace KeenSharp.Core.Tests;

/// <summary>The generation behind the debug check on arena objects: every reset and dispose starts a new one.</summary>
public class ArenaGenerationTests
{
    [Fact]
    public void A_Generation_Is_Current_Until_The_Arena_Resets()
    {
        var arena = new Arena();
        try
        {
            var first = arena.Generation;
            Assert.True(first.IsCurrent);
            Assert.Equal(first, arena.Generation);
            first.ThrowIfStale("Node");

            arena.Reset();
            Assert.False(first.IsCurrent);
            var second = arena.Generation;
            Assert.True(second.IsCurrent);
            Assert.Equal(first.Slot, second.Slot);
            Assert.Equal(first.Value + 1, second.Value);

            var e = Assert.Throws<StaleArenaObjectException>(() => first.ThrowIfStale("Node"));
            Assert.Equal("Node", e.TypeName);
            Assert.Contains($"allocated in generation {first.Value}, and the arena is at generation {second.Value}", e.Message);
        }
        finally
        {
            arena.Dispose();
        }
    }

    [Fact]
    public void Disposing_Makes_Every_Generation_Stale_And_A_Reused_Slot_Never_Matches_Again()
    {
        var arena = new Arena();
        var old = arena.Generation;
        arena.Dispose();
        Assert.False(old.IsCurrent);

        // Whoever gets the slot next continues its count, so the old generation never comes back.
        for (var i = 0; i < 4; i++)
        {
            var next = new Arena();
            try
            {
                Assert.NotEqual(old, next.Generation);
                Assert.False(old.IsCurrent);
            }
            finally
            {
                next.Dispose();
            }
        }
    }

    [Fact]
    public void The_Default_Generation_Is_Always_Current()
    {
        Assert.True(default(ArenaGeneration).IsCurrent);
        default(ArenaGeneration).ThrowIfStale("Node");
    }

    [Fact]
    public void An_Arena_Takes_A_Slot_Only_When_Asked()
    {
        // Resetting and disposing an arena nobody asked for its generation touches no table.
        var arena = new Arena();
        arena.Reset();
        arena.Dispose();

        var asked = new Arena();
        try
        {
            Assert.NotEqual(0, asked.Generation.Slot);
        }
        finally
        {
            asked.Dispose();
        }
    }
}
