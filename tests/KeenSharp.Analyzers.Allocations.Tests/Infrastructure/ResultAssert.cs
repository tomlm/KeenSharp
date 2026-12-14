using System.Linq;

namespace KeenSharp.Analyzers.Allocations.Tests.Infrastructure;

internal static class ResultAssert
{
    /// <summary>Asserts the violations' rule IDs, in order, with a readable failure listing.</summary>
    public static void Ids(VerificationResult result, params string[] expected)
    {
        var actual = result.Violations.Select(v => v.Rule.Id).ToArray();
        Assert.True(
            expected.SequenceEqual(actual),
            $"Expected [{string.Join(", ", expected)}] but got [{string.Join(", ", actual)}]:\n"
                + string.Join("\n", result.Violations.Select(v => $"  {v.Rule.Id} line {v.Line}: {v.Message}")));
    }

    public static void Clean(VerificationResult result) => Ids(result);
}
