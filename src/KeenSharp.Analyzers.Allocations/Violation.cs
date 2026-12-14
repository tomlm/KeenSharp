using System.Globalization;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>One allocation the analyzer found.</summary>
/// <param name="Rule">The rule it breaks.</param>
/// <param name="Member">The user-visible member that contains it (for a lambda or iterator, the method that declares it).</param>
/// <param name="Message">What allocates and how to avoid it.</param>
/// <param name="File">The source file, when the assembly has symbols.</param>
/// <param name="Line">The 1-based source line, or 0 without symbols.</param>
/// <param name="Column">The 1-based source column, or 0 without symbols.</param>
/// <param name="ILOffset">The offset of the offending instruction in the method body.</param>
public sealed record Violation(Rule Rule, string Member, string Message, string? File, int Line, int Column, int ILOffset)
{
    /// <summary>
    /// Formats the violation as an MSBuild canonical message (<c>file(line,col): warning KS001: ...</c>), so build
    /// output and IDEs show it as a clickable warning.
    /// </summary>
    /// <param name="assemblyPath">The origin to use when there is no source location.</param>
    public string ToMSBuildString(string assemblyPath)
    {
        var origin = File is null
            ? assemblyPath
            : string.Format(CultureInfo.InvariantCulture, "{0}({1},{2})", File, Line, Column);
        var category = Rule.Severity == Severity.Error ? "error" : "warning";
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}: {1} {2}: {3} ({4})",
            origin,
            category,
            Rule.Id,
            Message,
            Rule.HelpLink);
    }
}
