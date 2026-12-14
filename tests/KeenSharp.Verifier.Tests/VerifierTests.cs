using System.Linq;
using KeenSharp.Verifier.Tests.Infrastructure;
using static KeenSharp.Verifier.Tests.Infrastructure.Compiler;
using static KeenSharp.Verifier.Tests.Infrastructure.ResultAssert;

namespace KeenSharp.Verifier.Tests;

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
