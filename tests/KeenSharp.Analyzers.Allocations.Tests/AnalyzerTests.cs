using System.Linq;
using KeenSharp.Analyzers.Allocations.Tests.Infrastructure;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.Compiler;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.ResultAssert;

namespace KeenSharp.Analyzers.Allocations.Tests;

public class AllowGCTests
{
    [Fact]
    public void AllowGC_Method_Is_Not_Checked()
        => Clean(VerifyMembers("""
            [AllowGC("returns a list to the caller")]
            public List<int> M() => new List<int> { 1 };
            """));

    [Fact]
    public void AllowGC_Covers_Lambdas_And_Iterators_In_The_Method()
        => Clean(VerifyMembers("""
            [AllowGC]
            public IEnumerable<int> M(int limit)
            {
                Func<int, List<int>> make = n => new List<int>(n + limit);
                foreach (var i in make(1)) yield return i;
            }
            """));

    [Fact]
    public void AllowGC_Covers_Local_Functions()
        => Clean(VerifyMembers("""
            [AllowGC]
            public int M()
            {
                return Make().Count;
                static List<int> Make() => new List<int>();
            }
            """));

    [Fact]
    public void Lambda_In_Unmarked_Method_Is_Named_After_It()
    {
        var result = VerifyMembers("""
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
    public void AllowGC_Type_Covers_Every_Member()
        => Clean(VerifyMembers("""
            [AllowGC]
            public sealed class Boundary
            {
                public string Name { get; } = new string('x', 3);
                public object Box(int x) => x;
            }
            """));

    [Fact]
    public void AllowGC_Property_Covers_Accessors()
        => Clean(VerifyMembers("""
            [AllowGC]
            public string Text => 42.ToString();
            """));

    [Fact]
    public void AllowGC_Static_Constructor_Covers_Field_Initializers()
        => Clean(VerifyMembers("""
            static readonly object Gate = new object();
            [AllowGC("one-time setup")]
            static C() { }
            """));

    [Fact]
    public void Sites_Are_Counted()
    {
        var result = VerifyMembers("""
            [AllowGC] public object A() => new object();
            [AllowGC] public string B => 1.ToString();
            [AllowGC] public sealed class D { }
            """);
        Assert.Equal(["C.A", "C.B", "C.D"], result.AllowGCSites.OrderBy(s => s).ToArray());
    }
}

/// <summary>
/// Keen#'s <c>gc { ... }</c> lowers to its statements between <c>KeenSharp.Gc.Begin()</c> and <c>KeenSharp.Gc.End()</c>.
/// The verifier matches the markers by name, so these tests declare their own copy of <c>KeenSharp.Gc</c>.
/// </summary>
public class GcRegionTests
{
    private const string GcMarkers = """
        namespace KeenSharp
        {
            public static class Gc
            {
                public static void Begin() { }
                public static void End() { }
            }
        }
        """;

    private static VerificationResult VerifyWithMarkers(string members)
        => Verify(Wrap(members) + "\n" + GcMarkers);

    [Fact]
    public void Allocation_Inside_A_Gc_Region_Is_Allowed()
        => Clean(VerifyWithMarkers("""
            public int M()
            {
                KeenSharp.Gc.Begin();
                var list = new List<int> { 1, 2 };
                var text = 42.ToString();
                KeenSharp.Gc.End();
                return list.Count + text.Length;
            }
            """));

    [Fact]
    public void Allocation_Outside_The_Region_Is_Still_Reported()
        => Ids(VerifyWithMarkers("""
            public int M()
            {
                var before = new object();
                KeenSharp.Gc.Begin();
                var inside = new object();
                KeenSharp.Gc.End();
                var after = new int[4];
                return before.GetHashCode() + inside.GetHashCode() + after.Length;
            }
            """), "KS001", "KS003");

    [Fact]
    public void Nested_Regions_End_At_The_Outermost_End()
        => Ids(VerifyWithMarkers("""
            public int M()
            {
                KeenSharp.Gc.Begin();
                KeenSharp.Gc.Begin();
                var a = new object();
                KeenSharp.Gc.End();
                var b = new object();
                KeenSharp.Gc.End();
                var c = new object();
                return a.GetHashCode() + b.GetHashCode() + c.GetHashCode();
            }
            """), "KS001");

    [Fact]
    public void Each_Region_Counts_As_An_AllowGC_Site()
    {
        var result = VerifyWithMarkers("""
            public object M()
            {
                KeenSharp.Gc.Begin();
                var a = new object();
                KeenSharp.Gc.End();
                KeenSharp.Gc.Begin();
                var b = new object();
                KeenSharp.Gc.End();
                return a ?? b;
            }
            """);
        Clean(result);
        Assert.Equal(2, result.AllowGCSites.Count);
        Assert.All(result.AllowGCSites, s => Assert.StartsWith("C.M: gc { } block (Test.cs:", s));
    }
}

public class MarkerTests
{
    [Fact]
    public void Unmarked_Assembly_Is_Not_Checked()
    {
        var result = VerifyMembers("public object M() => new object();", noGC: false);
        Assert.False(result.IsNoGC);
        Assert.False(result.WasChecked);
        Clean(result);
    }

    [Fact]
    public void Unmarked_Assembly_Is_Checked_At_The_PooledGC_Level_When_Marker_Not_Required()
    {
        var options = new VerifierOptions { RequireLevelMarker = false };
        var result = Verify(Wrap("public object M() => new object(); public byte[] R() => ArrayPool<byte>.Shared.Rent(16);", noGC: false), options);
        Assert.True(result.WasChecked);
        Assert.Equal(VerificationLevel.None, result.DeclaredLevel);
        Assert.Equal(VerificationLevel.PooledGC, result.Level);
        Ids(result, "KS001");
    }
}

public class LocationTests
{
    [Fact]
    public void Violation_Points_At_Source_Line()
    {
        // Wrap puts members after 10 lines of usings, the marker and the class header.
        var result = VerifyMembers("""
            public int M()
            {
                var x = 1;
                var list = new List<int>();
                return list.Count + x;
            }
            """);
        var violation = Assert.Single(result.Violations);
        Assert.Equal(FileName, violation.File);
        Assert.Equal(14, violation.Line);
        Assert.Equal("C.M", violation.Member);
    }

    [Fact]
    public void MSBuild_Format_Is_Canonical()
    {
        var violation = Assert.Single(VerifyMembers("public object M() => new object();").Violations);
        var text = violation.ToMSBuildString("Test.dll");
        Assert.Matches(@"^Test\.cs\(\d+,\d+\): error KS001: 'C\.M' allocates 'Object' with new\.", text);
    }
}
