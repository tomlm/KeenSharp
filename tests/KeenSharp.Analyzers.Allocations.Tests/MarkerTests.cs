using KeenSharp.Analyzers.Allocations.Tests.Infrastructure;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.Compiler;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.ResultAssert;

namespace KeenSharp.Analyzers.Allocations.Tests;

/// <summary>The two verification levels, read from the assembly's attribute.</summary>
public class LevelTests
{
    private const string Allocates = "public object M() => new object();";

    [Theory]
    [InlineData("PooledGC", VerificationLevel.PooledGC)]
    [InlineData("NoGC", VerificationLevel.NoGC)]
    public void Each_Level_Is_Read_From_The_Attribute_And_Runs_The_Allocation_Rules(string marker, VerificationLevel level)
    {
        var result = VerifyAt(Allocates, null, marker);
        Assert.Equal(level, result.DeclaredLevel);
        Assert.Equal(level, result.Level);
        Assert.True(result.WasChecked);
        Assert.Equal(level == VerificationLevel.NoGC, result.IsNoGC);
        Assert.Equal(level == VerificationLevel.PooledGC, result.IsPooledGC);
        Ids(result, "KS001");
    }

    [Fact]
    public void Remedy_Matches_The_Level()
    {
        Assert.Contains("a pool", Assert.Single(VerifyAt(Allocates, null, "PooledGC").Violations).Message);
        Assert.Contains("native memory", Assert.Single(VerifyAt(Allocates, null, "NoGC").Violations).Message);
    }

    [Fact]
    public void Both_Attributes_Is_An_Error_And_Nothing_Is_Checked()
    {
        var result = VerifyAt(Allocates, null, "PooledGC", "NoGC");
        Assert.False(result.WasChecked);
        Assert.True(result.HasErrors);
        var violation = Assert.Single(result.Violations);
        Assert.Equal("KS000", violation.Rule.Id);
        Assert.Contains("both [assembly: PooledGC] and [assembly: NoGC]", violation.Message);
    }

    [Theory]
    [InlineData("NoGC", new[] { "PooledGC" })]
    [InlineData("PooledGC", new[] { "NoGC" })]
    [InlineData("PooledGC", new string[0])]
    public void Expected_Level_That_Disagrees_With_The_Attribute_Is_An_Error(string expected, string[] markers)
    {
        var options = new VerifierOptions { ExpectedLevel = System.Enum.Parse<VerificationLevel>(expected) };
        var result = VerifyAt(Allocates, options, markers);
        Assert.False(result.WasChecked);
        var violation = Assert.Single(result.Violations);
        Assert.Equal("KS000", violation.Rule.Id);
        Assert.Contains("KeenSharpVerifyLevel", violation.Message);
    }

    [Fact]
    public void Expected_Level_That_Agrees_Is_Checked()
    {
        var options = new VerifierOptions { ExpectedLevel = VerificationLevel.PooledGC };
        Ids(VerifyAt(Allocates, options, "PooledGC"), "KS001");
    }
}

/// <summary>KS006: managed pools are allowed at the PooledGC level and rejected at the NoGC level.</summary>
public class KS006_ManagedPoolTests
{
    private const string ArrayPoolUse = """
        public int M()
        {
            var array = ArrayPool<byte>.Shared.Rent(64);
            var length = array.Length;
            ArrayPool<byte>.Shared.Return(array);
            return length;
        }
        """;

    // A stand-in with KeenSharp.Core's names: the list matches by full type name.
    private const string KeenSharpPoolUse = """
        public int M()
        {
            var pool = new KeenSharp.Pool<int>(4);
            var lease = pool.New();
            var length = lease.Length;
            lease.Dispose();
            return length;
        }
        }

        namespace KeenSharp
        {
            public struct Pool<T>
            {
                private int _capacity;
                public Pool(int capacity) => _capacity = capacity;
                public Lease<T> New() => new Lease<T>(_capacity);
            }

            public struct Lease<T>
            {
                public Lease(int length) => Length = length;
                public int Length { get; }
                public void Dispose() { }
            }
        """;

    [Fact]
    public void ArrayPool_Is_Allowed_At_PooledGC()
        => Clean(VerifyAt(ArrayPoolUse, null, "PooledGC"));

    [Fact]
    public void ArrayPool_Is_Rejected_At_NoGC()
    {
        var result = VerifyAt(ArrayPoolUse, null, "NoGC");
        Ids(result, "KS006", "KS006", "KS006", "KS006");
        Assert.Contains("ArrayPool<Byte>.get_Shared", result.Violations[0].Message);
        Assert.Contains("ArrayPool<Byte>.Rent", result.Violations[1].Message);
    }

    [Fact]
    public void KeenSharp_Pool_Is_Allowed_At_PooledGC()
        => Clean(VerifyAt(KeenSharpPoolUse, null, "PooledGC"));

    [Fact]
    public void KeenSharp_Pool_Is_Rejected_At_NoGC()
    {
        var result = VerifyAt(KeenSharpPoolUse, null, "NoGC");
        Assert.All(result.Violations, v => Assert.Equal("KS006", v.Rule.Id));
        Assert.Contains(result.Violations, v => v.Message.Contains("new KeenSharp.Pool<Int32>"));
        Assert.Contains(result.Violations, v => v.Message.Contains("KeenSharp.Pool<Int32>.New"));
        Assert.Contains(result.Violations, v => v.Message.Contains("KeenSharp.Lease<Int32>.Dispose"));
    }

    [Fact]
    public void A_Pool_Derived_From_A_Recognized_One_Counts()
    {
        const string Members = """
            public int[] M(MyPool pool) => pool.Rent(4);

            [AllowGC("a pool implementation: its constructor calls ArrayPool<T>'s")]
            public sealed class MyPool : ArrayPool<int>
            {
                public override int[] Rent(int minimumLength) => new int[minimumLength];
                public override void Return(int[] array, bool clearArray = false) { }
            }
            """;
        Clean(VerifyAt(Members, null, "PooledGC"));
        Ids(VerifyAt(Members, null, "NoGC"), "KS006");
    }

    [Fact]
    public void AllowGC_Covers_Managed_Pools_At_NoGC()
        => Clean(VerifyAt("[AllowGC(\"interop with a pooled API\")]\n" + ArrayPoolUse, null, "NoGC"));

    [Fact]
    public void MemoryPool_Rent_Allocates_An_Owner_Per_Call_So_KS004_Reports_It_At_PooledGC()
    {
        var result = VerifyAt("""
            public int M()
            {
                using var owner = MemoryPool<byte>.Shared.Rent(64);
                return owner.Memory.Length;
            }
            """, null, "PooledGC");
        var violation = Assert.Single(result.Violations);
        Assert.Equal("KS004", violation.Rule.Id);
        Assert.Contains("owner object on every call", violation.Message);
    }

    [Fact]
    public void Native_Memory_Is_Fine_At_Both_Levels()
    {
        const string Members = """
            public unsafe int M()
            {
                var p = (int*)System.Runtime.InteropServices.NativeMemory.Alloc(16);
                p[0] = 1;
                var value = p[0];
                System.Runtime.InteropServices.NativeMemory.Free(p);
                return value;
            }
            """;
        Clean(VerifyAt(Members, null, "PooledGC"));
        Clean(VerifyAt(Members, null, "NoGC"));
    }
}
