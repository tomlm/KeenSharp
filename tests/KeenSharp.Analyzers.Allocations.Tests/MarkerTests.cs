using System.Linq;
using KeenSharp.Analyzers.Allocations.Tests.Infrastructure;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.Compiler;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.ResultAssert;

namespace KeenSharp.Analyzers.Allocations.Tests;

/// <summary>Which code <c>[AllocationFree]</c> covers: the nearest marker wins.</summary>
public class MarkerTests
{
    private const string Allocates = "public object M() => new object();";

    [Fact]
    public void Unmarked_Assembly_Is_Not_Checked()
    {
        var result = CheckMembers(Allocates, assemblyMarked: false);
        Assert.False(result.IsAssemblyMarked);
        Assert.False(result.WasChecked);
        Assert.Equal(0, result.MethodsChecked);
        Clean(result);
    }

    [Fact]
    public void Assembly_Marker_Checks_Every_Type()
    {
        var result = CheckMembers(Allocates);
        Assert.True(result.IsAssemblyMarked);
        Assert.True(result.WasChecked);
        Ids(result, "KS001");
    }

    [Fact]
    public void Member_Marker_Checks_Only_That_Member()
        => Ids(CheckMembers("""
            [AllocationFree]
            public object A() => new object();
            public object B() => new object();
            """, assemblyMarked: false), "KS001");

    [Fact]
    public void Type_Marker_Checks_Its_Members_And_Nested_Types()
    {
        var result = CheckMembers("""
            public object Outside() => new object();

            [AllocationFree]
            public sealed class Hot
            {
                public object A() => new object();
                public sealed class Inner
                {
                    public object B() => new object();
                }
            }
            """, assemblyMarked: false);
        Ids(result, "KS001", "KS001");
        Assert.Equal(["C.Hot.A", "C.Hot.Inner.B"], result.Violations.Select(v => v.Member).ToArray());
    }

    [Fact]
    public void Property_Marker_Covers_Its_Accessors()
        => Ids(CheckMembers("""
            [AllocationFree]
            public string Text => 42.ToString();
            """, assemblyMarked: false), "KS004");

    [Fact]
    public void Member_Opt_Out_Leaves_It_Out_Of_A_Marked_Assembly()
        => Clean(CheckMembers("""
            [AllocationFree(false)]
            public List<int> M() => new List<int> { 1 };
            """));

    [Fact]
    public void Member_Marker_Opts_Back_In_Under_An_Opted_Out_Type()
        => Ids(CheckMembers("""
            [AllocationFree(false)]
            public sealed class Setup
            {
                public object A() => new object();
                [AllocationFree] public object B() => new object();
            }
            """), "KS001");

    [Fact]
    public void Type_Opt_Out_Covers_Every_Member()
        => Clean(CheckMembers("""
            [AllocationFree(false)]
            public sealed class Boundary
            {
                public string Name { get; } = new string('x', 3);
                public object Box(int x) => x;
            }
            """));

    [Fact]
    public void Property_Opt_Out_Covers_Its_Accessors()
        => Clean(CheckMembers("""
            [AllocationFree(false)]
            public string Text => 42.ToString();
            """));

    [Fact]
    public void Static_Constructor_Opt_Out_Covers_Field_Initializers()
        => Clean(CheckMembers("""
            static readonly object Gate = new object();
            [AllocationFree(false)]
            static C() { }
            """));

    [Fact]
    public void Opt_Out_Covers_Lambdas_And_Iterators_In_The_Method()
        => Clean(CheckMembers("""
            [AllocationFree(false)]
            public IEnumerable<int> M(int limit)
            {
                Func<int, List<int>> make = n => new List<int>(n + limit);
                foreach (var i in make(1)) yield return i;
            }
            """));

    [Fact]
    public void Opt_Out_Covers_Local_Functions()
        => Clean(CheckMembers("""
            [AllocationFree(false)]
            public int M()
            {
                return Make().Count;
                static List<int> Make() => new List<int>();
            }
            """));

    [Fact]
    public void Member_Marker_Covers_Its_Lambdas()
    {
        var result = CheckMembers("""
            [AllocationFree]
            public void M()
            {
                Action<int> wrap = static x => new List<int>(x).Clear();
                wrap(1);
            }
            """, assemblyMarked: false);
        Ids(result, "KS001", "KS001");
        Assert.All(result.Violations, v => Assert.Equal("C.M", v.Member));
    }

    [Fact]
    public void Lambda_In_Marked_Method_Is_Named_After_It()
    {
        var result = CheckMembers("""
            public void M(Action<int> sink)
            {
                Action<int> wrap = static x => new List<int>(x).Clear();
                wrap(1);
            }
            """);
        Ids(result, "KS001", "KS001");
        Assert.All(result.Violations, v => Assert.Equal("C.M", v.Member));
    }

    [Fact]
    public void CheckAll_Checks_An_Unmarked_Assembly_But_Respects_Opt_Outs()
    {
        var options = new AllocationAnalyzerOptions { CheckAll = true };
        var result = CheckMembers("""
            public object M() => new object();
            [AllocationFree(false)] public object Setup() => new object();
            """, assemblyMarked: false, options);
        Assert.False(result.IsAssemblyMarked);
        Assert.True(result.WasChecked);
        Ids(result, "KS001");
        Assert.Equal("C.M", result.Violations[0].Member);
    }
}

/// <summary>Allocating through an allocator or pool is fine, managed or native; calls into them are counted.</summary>
public class PoolTests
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

    // Stand-ins with KeenSharp.Core's names: the list matches by full type name.
    private const string KeenSharpPoolUse = """
        public int M(KeenSharp.InstancePool<Node> objects)
        {
            var pool = new KeenSharp.Pool<int>(4);
            var lease = pool.New();
            var length = lease.Length;
            lease.Dispose();
            var array = new KeenSharp.OwnedArray<int>(lease);
            return length + array.Length + objects.NewObject().Value;
        }
        }

        public sealed class Node
        {
            public int Value;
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

            public struct OwnedArray<T>
            {
                public OwnedArray(Lease<T> lease) => Length = lease.Length;
                public int Length { get; }
            }

            [AllocationFree(false)]
            public sealed class InstancePool<T> where T : class, new()
            {
                public T NewObject() => new T();
            }
        """;

    [Fact]
    public void ArrayPool_Is_Allowed_And_Counted()
    {
        var result = CheckMembers(ArrayPoolUse);
        Clean(result);
        Assert.Equal(4, result.PoolCalls);
    }

    [Fact]
    public void KeenSharp_Allocators_Are_Allowed_And_Counted()
    {
        var result = CheckMembers(KeenSharpPoolUse);
        Clean(result);
        Assert.True(result.PoolCalls >= 5, $"{result.PoolCalls} pool calls");
    }

    [Fact]
    public void A_Pool_Derived_From_A_Recognized_One_Counts()
    {
        var result = CheckMembers("""
            public int[] M(MyPool pool) => pool.Rent(4);

            [AllocationFree(false)]
            public sealed class MyPool : ArrayPool<int>
            {
                public override int[] Rent(int minimumLength) => new int[minimumLength];
                public override void Return(int[] array, bool clearArray = false) { }
            }
            """);
        Clean(result);
        Assert.Equal(1, result.PoolCalls);
    }

    [Fact]
    public void MemoryPool_Rent_Allocates_An_Owner_Per_Call_So_KS004_Reports_It()
    {
        var result = CheckMembers("""
            public int M()
            {
                using var owner = MemoryPool<byte>.Shared.Rent(64);
                return owner.Memory.Length;
            }
            """);
        var violation = Assert.Single(result.Violations);
        Assert.Equal("KS004", violation.Rule.Id);
        Assert.Contains("owner object on every call", violation.Message);
    }

    [Fact]
    public void Native_Memory_Is_Fine()
        => Clean(CheckMembers("""
            public unsafe int M()
            {
                var p = (int*)System.Runtime.InteropServices.NativeMemory.Alloc(16);
                p[0] = 1;
                var value = p[0];
                System.Runtime.InteropServices.NativeMemory.Free(p);
                return value;
            }
            """));
}
