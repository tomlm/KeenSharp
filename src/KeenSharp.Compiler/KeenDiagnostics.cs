using Microsoft.CodeAnalysis;

namespace KeenSharp.Compiler;

/// <summary>
/// Keen#-specific diagnostics. Ownership errors (use after move, leaks, implicit copies) are not here: Patina reports
/// them on the lowered code, and <c>#line</c> puts them on <c>.keen</c> lines.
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
}
