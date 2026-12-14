using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace KeenSharp.Compiler;

/// <summary>A <c>.ks</c> source file.</summary>
/// <param name="Path">The file's path; generated <c>#line</c> directives and diagnostics use it as given.</param>
/// <param name="Text">The file's contents.</param>
public sealed record KeenSource(string Path, string Text);

/// <summary>The lowered C# for one <c>.ks</c> file.</summary>
/// <param name="SourcePath">The <c>.ks</c> file it came from.</param>
/// <param name="Text">The C#, with <c>#line</c> directives pointing back at <paramref name="SourcePath"/>.</param>
public sealed record KeenOutput(string SourcePath, string Text)
{
    /// <summary>
    /// The output file name: <c>Name.ks.cs</c>. Not <c>.g.cs</c>: Roslyn treats files named that way as generated
    /// code, and analyzers that skip generated code (Patina among them) would never see the lowered code.
    /// </summary>
    public string FileName => OutputFileName(SourcePath);

    /// <summary>The output file name for a <c>.ks</c> path.</summary>
    public static string OutputFileName(string keenPath) => System.IO.Path.GetFileNameWithoutExtension(keenPath) + ".ks.cs";
}

/// <summary>Inputs besides the <c>.ks</c> files: what the project's C# compilation would see.</summary>
public sealed class KeenCompileOptions
{
    /// <summary>The project's references.</summary>
    public IList<MetadataReference> References { get; } = new List<MetadataReference>();

    /// <summary>The project's other C# files, so <c>.ks</c> code can use their types (and they its types).</summary>
    public IList<SyntaxTree> CSharpTrees { get; } = new List<SyntaxTree>();

    /// <summary>Language version and preprocessor symbols.</summary>
    public CSharpParseOptions ParseOptions { get; set; } = new(LanguageVersion.Latest);

    /// <summary>
    /// Write the debug check on arena objects: each arena class gets an <c>ArenaGeneration</c> field (each native class a
    /// header word), set when an arena hands the object out, and every member access through a reference to one checks
    /// that the arena hasn't been reset or disposed since (<c>StaleArenaObjectException</c>). The build turns it on for
    /// Debug (<c>KeenSharpArenaChecks</c>); off, the lowered code has no field, header or check.
    /// </summary>
    public bool ArenaChecks { get; set; }

    /// <summary>Options for the binding compilation (nullable context, unsafe code).</summary>
    public CSharpCompilationOptions CompilationOptions { get; set; } = new(
        OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, allowUnsafe: true);
}

/// <summary>The lowered files and the Keen# diagnostics.</summary>
public sealed class KeenCompileResult
{
    internal KeenCompileResult(IReadOnlyList<KeenOutput> outputs, IReadOnlyList<Diagnostic> diagnostics, CSharpCompilation binding)
    {
        Outputs = outputs;
        Diagnostics = diagnostics;
        BindingCompilation = binding;
    }

    /// <summary>One lowered file per <c>.ks</c> file, in input order.</summary>
    public IReadOnlyList<KeenOutput> Outputs { get; }

    /// <summary>KEEN diagnostics, at <c>.ks</c> locations, in file and position order.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <summary>Whether any diagnostic is an error.</summary>
    public bool HasErrors => Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    /// <summary>The compilation the <c>.ks</c> files were bound in (desugared, before lowering), for tests and tools.</summary>
    public CSharpCompilation BindingCompilation { get; }
}

/// <summary>
/// The Keen# front end: desugar each <c>.ks</c> file, bind them all with the project's C# files and references,
/// lower each one to C#.
/// </summary>
/// <remarks>
/// C# errors in <c>.ks</c> code (a type that doesn't exist, a syntax error) are not reported here: the lowered code
/// keeps them, and the C# compiler reports them at the <c>.ks</c> location through <c>#line</c>.
/// </remarks>
public static class KeenCompiler
{
    /// <summary>Compiles <paramref name="sources"/>.</summary>
    public static KeenCompileResult Compile(IReadOnlyList<KeenSource> sources, KeenCompileOptions? options = null)
    {
        options ??= new KeenCompileOptions();
        var diagnostics = new List<Diagnostic>();

        var desugared = sources.Select(s => Desugarer.Desugar(s.Text, s.Path, options.ParseOptions)).ToList();
        diagnostics.AddRange(desugared.SelectMany(d => d.Diagnostics));

        var keenTrees = desugared
            .Select(d => CSharpSyntaxTree.ParseText(d.Text, options.ParseOptions, d.Path, System.Text.Encoding.UTF8))
            .ToList();
        var markers = CSharpSyntaxTree.ParseText(Desugarer.MarkerSource, options.ParseOptions, "__KeenMarkers.cs");
        var binding = CSharpCompilation.Create(
            "KeenSharp.Binding",
            [.. keenTrees, .. options.CSharpTrees, markers],
            options.References,
            options.CompilationOptions);

        var facts = new OwnershipFacts(keenTrees, binding);
        var outputs = new List<KeenOutput>();
        for (var i = 0; i < keenTrees.Count; i++)
        {
            var tree = keenTrees[i];
            var source = desugared[i];
            var lowerer = new Lowerer(binding.GetSemanticModel(tree), facts, source, diagnostics, options.ArenaChecks);
            var root = (CompilationUnitSyntax)lowerer.Visit(tree.GetRoot())!;
            var newLine = source.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var text = Header(source.Path, newLine) + LineDirectiveWriter.Write(root, source.Path, newLine);
            outputs.Add(new KeenOutput(source.Path, text));
        }

        var ordered = diagnostics
            .OrderBy(d => d.Location.SourceTree?.FilePath ?? d.Location.GetLineSpan().Path, StringComparer.Ordinal)
            .ThenBy(d => d.Location.GetLineSpan().StartLinePosition)
            .ToList();
        return new KeenCompileResult(outputs, ordered, binding);
    }

    private static string Header(string path, string newLine)
        => "// Lowered from " + Path.GetFileName(path) + " by the Keen# compiler (keensharp). Edit the .ks file, not this one." + newLine
            + "// #line directives map the code back to the .ks source, for diagnostics and the debugger." + newLine;
}
