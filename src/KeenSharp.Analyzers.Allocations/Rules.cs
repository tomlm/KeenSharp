using System.Collections.Generic;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>How a rule's findings are reported.</summary>
public enum Severity
{
    /// <summary>Reported, but does not fail the build (unless the project treats warnings as errors).</summary>
    Warning,

    /// <summary>Fails the build.</summary>
    Error,
}

/// <summary>A check the allocation analyzer runs on every method body that <c>[AllocationFree]</c> covers.</summary>
/// <param name="Id">The diagnostic ID, such as <c>KS001</c>.</param>
/// <param name="Severity">Whether a finding fails the build.</param>
/// <param name="Title">A one-line summary of what the rule reports.</param>
public sealed record Rule(string Id, Severity Severity, string Title)
{
    /// <summary>The documentation page for the rule.</summary>
    public string HelpLink => "https://github.com/keensharp/keensharp/blob/main/docs/rules/" + Id + ".md";
}

/// <summary>The allocation analyzer's rules. Every allocation rule is a warning.</summary>
public static class Rules
{
    /// <summary>The assembly can't be read. Reported once, for the assembly, by the command line tool.</summary>
    public static readonly Rule KS000_UnreadableAssembly = new("KS000", Severity.Error, "The assembly can't be read");

    /// <summary><c>newobj</c> on a reference type: classes, delegates, closures, iterator state machines.</summary>
    public static readonly Rule KS001_NewReferenceType = new("KS001", Severity.Warning, "Allocates a reference type with new");

    /// <summary><c>box</c> of a value type.</summary>
    public static readonly Rule KS002_Box = new("KS002", Severity.Warning, "Boxes a value type");

    /// <summary><c>newarr</c>: every managed array lives on the GC heap.</summary>
    public static readonly Rule KS003_NewArray = new("KS003", Severity.Warning, "Allocates an array");

    /// <summary>A call to a BCL member known to allocate.</summary>
    public static readonly Rule KS004_AllocatingCall = new("KS004", Severity.Warning, "Calls a member that allocates");

    /// <summary>A <see cref="string"/> literal outside a throw path, keeping <see cref="string"/> at the boundary.</summary>
    public static readonly Rule KS005_StringLiteral = new("KS005", Severity.Warning, "Uses a System.String literal outside a throw path");

    /// <summary>Every rule a method body is checked against, in ID order (KS000 is about the assembly, not a body).</summary>
    public static IReadOnlyList<Rule> All { get; } =
    [
        KS001_NewReferenceType,
        KS002_Box,
        KS003_NewArray,
        KS004_AllocatingCall,
        KS005_StringLiteral,
    ];
}
