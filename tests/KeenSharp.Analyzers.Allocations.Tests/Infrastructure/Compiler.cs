using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace KeenSharp.Analyzers.Allocations.Tests.Infrastructure;

/// <summary>Compiles test source in memory (Release, portable PDB) and runs the allocation analyzer on the result.</summary>
internal static class Compiler
{
    public const string FileName = "Test.cs";

    private static readonly MetadataReference[] References = BuildReferences();

    /// <summary>
    /// Wraps members in an assembly with common usings, marked <c>[assembly: AllocationFree]</c> unless
    /// <paramref name="assemblyMarked"/> is false, and analyzes it.
    /// </summary>
    public static AllocationAnalysis CheckMembers(string members, bool assemblyMarked = true, AllocationAnalyzerOptions? options = null)
        => Check(Wrap(members, assemblyMarked), options);

    /// <summary>Compiles and analyzes a whole compilation unit.</summary>
    public static AllocationAnalysis Check(string source, AllocationAnalyzerOptions? options = null)
    {
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.Preview),
            path: FileName,
            encoding: System.Text.Encoding.UTF8);
        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            [tree],
            References,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                allowUnsafe: true,
                nullableContextOptions: NullableContextOptions.Enable));

        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (!emit.Success)
        {
            throw new InvalidOperationException("Test source does not compile:\n" + string.Join("\n", errors));
        }

        pe.Position = 0;
        pdb.Position = 0;
        return AllocationAnalyzer.Analyze(pe, pdb, options);
    }

    public static string Wrap(string members, bool assemblyMarked = true) => $$"""
        using System;
        using System.Buffers;
        using System.Collections;
        using System.Collections.Generic;
        using System.Linq;
        using KeenSharp;
        {{(assemblyMarked ? "[assembly: AllocationFree]" : string.Empty)}}

        public partial class C
        {
        {{members}}
        }
        """;

    private static MetadataReference[] BuildReferences()
    {
        var platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal)
                || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll");
        return platform
            .Append(typeof(AllocationFreeAttribute).Assembly.Location)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray();
    }
}
