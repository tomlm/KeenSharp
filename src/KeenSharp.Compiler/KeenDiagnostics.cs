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

    // KEEN005 is retired: it reported two allocators serving the same type in one scope ('using new' routing, named and
    // unnamed allocators). Every allocation names its allocator now ('new(x)'), so nothing can be ambiguous. The ID is
    // not reused.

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

    // KEEN009 is retired: it reported a call to a 'uses allocator' method with no allocator in scope. 'uses allocator'
    // was removed (KEEN012): a method that allocates takes its allocator as an ordinary parameter. The ID is not reused.

    /// <summary>
    /// KEEN010: <c>new(arena) C(...)</c>, where the owned class <c>C</c> can't be an arena class: its drop does
    /// something (it owns a resource, an allocator or an owned array, or has a <c>Dispose</c>), which an arena would never
    /// run, or its objects can't be reused (a base or derived class, a get-only auto-property).
    /// </summary>
    public static readonly DiagnosticDescriptor KEEN010_NotArenaClass = new(
        "KEEN010", "This class can't be allocated from that allocator", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>
    /// KEEN011: <c>using new A(...);</c> (block- or class-scoped allocation routing) or <c>using A name ...;</c> in a type
    /// body. Both were removed: an allocator is an ordinary owned local or field, and each allocation names it with
    /// <c>new(x)</c>. The message gives the replacement.
    /// </summary>
    public static readonly DiagnosticDescriptor KEEN011_UsingNewRemoved = new(
        "KEEN011", "'using new' was removed", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>
    /// KEEN012: <c>uses allocator</c>, which was removed: a method that allocates takes its allocator as an ordinary generic
    /// <c>ref</c> parameter. The message gives the replacement.
    /// </summary>
    public static readonly DiagnosticDescriptor KEEN012_UsesAllocatorRemoved = new(
        "KEEN012", "'uses allocator' was removed", "{0}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
}
