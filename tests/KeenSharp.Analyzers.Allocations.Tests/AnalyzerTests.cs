using KeenSharp.Analyzers.Allocations.Tests.Infrastructure;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.Compiler;

namespace KeenSharp.Analyzers.Allocations.Tests;

public class LocationTests
{
    [Fact]
    public void Violation_Points_At_Source_Line()
    {
        // Wrap puts members after 10 lines of usings, the marker and the class header.
        var result = CheckMembers("""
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
    public void MSBuild_Format_Is_A_Canonical_Warning()
    {
        var violation = Assert.Single(CheckMembers("public object M() => new object();").Violations);
        var text = violation.ToMSBuildString("Test.dll");
        Assert.Matches(@"^Test\.cs\(\d+,\d+\): warning KS001: 'C\.M' allocates 'Object' with new\.", text);
    }
}
