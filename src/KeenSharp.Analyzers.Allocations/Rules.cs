using System.Collections.Generic;

namespace KeenSharp.Analyzers.Allocations;

/// <summary>How a rule's violations are reported.</summary>
public enum Severity
{
    /// <summary>Reported, but does not fail the build.</summary>
    Warning,

    /// <summary>Fails the build.</summary>
    Error,
}

/// <summary>A check the verifier runs on every method body of a <c>PooledGC</c> or <c>NoGC</c> assembly.</summary>
/// <param name="Id">The diagnostic ID, such as <c>KS001</c>.</param>
/// <param name="Severity">Whether a violation fails the build.</param>
/// <param name="Title">A one-line summary of what the rule rejects.</param>
public sealed record Rule(string Id, Severity Severity, string Title)
{
    /// <summary>The documentation page for the rule.</summary>
    public string HelpLink => "https://github.com/keensharp/keensharp/blob/main/docs/rules/" + Id + ".md";
}

/// <summary>The verifier's rules.</summary>
public static class Rules
{
    /// <summary>
    /// The assembly's verification level is invalid: it carries both <c>[assembly: PooledGC]</c> and
    /// <c>[assembly: NoGC]</c>, or it doesn't match the level the build expects. Reported once, for the assembly.
    /// </summary>
    public static readonly Rule KS000_InvalidLevel = new("KS000", Severity.Error, "The assembly's verification level is invalid");

    /// <summary><c>newobj</c> on a reference type: classes, delegates, closures, iterator state machines.</summary>
    public static readonly Rule KS001_NewReferenceType = new("KS001", Severity.Error, "Allocates a reference type with new");

    /// <summary><c>box</c> of a value type.</summary>
    public static readonly Rule KS002_Box = new("KS002", Severity.Error, "Boxes a value type");

    /// <summary><c>newarr</c>: every managed array lives on the GC heap.</summary>
    public static readonly Rule KS003_NewArray = new("KS003", Severity.Error, "Allocates an array");

    /// <summary>A call to a BCL member known to allocate.</summary>
    public static readonly Rule KS004_AllocatingCall = new("KS004", Severity.Error, "Calls a member that allocates");

    /// <summary>A <see cref="string"/> literal outside a throw path, keeping <see cref="string"/> at the boundary.</summary>
    public static readonly Rule KS005_StringLiteral = new("KS005", Severity.Warning, "Uses a System.String literal outside a throw path");

    /// <summary>
    /// A call into a recognized managed pool (<c>ArrayPool&lt;T&gt;</c>, KeenSharp's <c>Pool&lt;T&gt;</c>, ...) in a
    /// <c>NoGC</c> assembly. Allowed at the <c>PooledGC</c> level.
    /// </summary>
    public static readonly Rule KS006_ManagedPoolInNoGC = new("KS006", Severity.Error, "Uses a managed pool in a NoGC assembly");

    /// <summary>Every rule a method body is checked against, in ID order (KS000 is about the assembly, not a body).</summary>
    public static IReadOnlyList<Rule> All { get; } =
    [
        KS001_NewReferenceType,
        KS002_Box,
        KS003_NewArray,
        KS004_AllocatingCall,
        KS005_StringLiteral,
        KS006_ManagedPoolInNoGC,
    ];
}
