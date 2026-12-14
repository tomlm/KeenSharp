using Microsoft.CodeAnalysis;

namespace KeenSharp.Compiler;

/// <summary>
/// Keen#-specific diagnostics. Ownership errors (use after move, leaks, implicit copies) are not here: Patina reports
/// them on the lowered code, and <c>#line</c> puts them on <c>.ks</c> lines.
/// </summary>
public static class KeenDiagnostics
{
    private const string Category = "Keen";

    /// <summary>KEEN000: the compiler could not run (bad arguments, an unreadable file, duplicate output names).</summary>
    public static readonly DiagnosticDescriptor KEEN000_Usage = new(
        "KEEN000", "Keen# compiler error", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>KEEN001: a malformed Keen# form, such as <c>move</c> on something that isn't a variable or field.</summary>
    public static readonly DiagnosticDescriptor KEEN001_Syntax = new(
        "KEEN001", "Malformed Keen# form", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>KEEN002: <c>take</c> on something other than a field.</summary>
    public static readonly DiagnosticDescriptor KEEN002_TakeNotField = new(
        "KEEN002", "'take' needs a field", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    // KEEN003 is retired: it reported 'new T[n]' with no allocator in an assembly that forbade GC allocation, and the
    // language no longer has allocation levels. The ID is not reused.

    // KEEN004 is retired: it required 'move' on the receiver of a consuming method ('move this'). Consuming methods are
    // Patina's [ConsumesThis] now, and the call site needs no 'move': Patina moves the receiver, and reports a borrowed
    // one (PAT028). The ID is not reused.

    /// <summary>
    /// KEEN005: two allocators serve the same type in one scope and one of them is unnamed (it could never be selected),
    /// or two named ones both could serve a plain <c>new</c>.
    /// </summary>
    public static readonly DiagnosticDescriptor KEEN005_AmbiguousAllocator = new(
        "KEEN005", "Two allocators serve the same type", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>
    /// KEEN006: an owned local or parameter handed to a new owner (an owning parameter, an owned field) without
    /// <c>move</c>. Patina accepts the implicit transfer, but the compiler would still drop the local at scope end.
    /// </summary>
    public static readonly DiagnosticDescriptor KEEN006_MissingMove = new(
        "KEEN006", "Ownership transfer needs 'move'", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>
    /// KEEN007: <c>move</c> into a parameter that only borrows. The source is emptied but nothing takes ownership, so
    /// the value would leak.
    /// </summary>
    public static readonly DiagnosticDescriptor KEEN007_MoveIntoBorrow = new(
        "KEEN007", "'move' into a borrowing parameter", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>KEEN008 (info): <c>using var</c> on a value Keen# already drops at scope end. It still compiles, as C#.</summary>
    public static readonly DiagnosticDescriptor KEEN008_RedundantUsing = new(
        "KEEN008", "'using' is redundant on an owned value", "{0}", Category, DiagnosticSeverity.Info, isEnabledByDefault: true);

    /// <summary>
    /// KEEN009: a call to a <c>uses allocator</c> method where no allocator serving objects is in scope: no block
    /// allocator before it, no caller's allocator (the calling method isn't <c>uses allocator</c>), no class allocator.
    /// </summary>
    public static readonly DiagnosticDescriptor KEEN009_NoAllocator = new(
        "KEEN009", "No allocator for a 'uses allocator' call", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>
    /// KEEN010: <c>new C(...)</c> from an arena, where the owned class <c>C</c> can't be an arena class: its drop does
    /// something (it owns a resource, an allocator or an owned array, or has a <c>Dispose</c>), which an arena would never
    /// run, or its objects can't be reused (a base or derived class, a get-only auto-property).
    /// </summary>
    public static readonly DiagnosticDescriptor KEEN010_NotArenaClass = new(
        "KEEN010", "This class can't be allocated from an arena", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
}
