using System;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;

namespace KeenSharp.Analyzers.Allocations.Tests.Infrastructure;

/// <summary>Compiles test source in memory (Release, portable PDB) and runs the verifier on the result.</summary>
internal static class Compiler
{
    public const string FileName = "Test.cs";

    private static readonly MetadataReference[] References = BuildReferences();

    /// <summary>Wraps members in a NoGC assembly with common usings and verifies it.</summary>
    public static VerificationResult VerifyMembers(string members, bool noGC = true)
        => Verify(Wrap(members, noGC));

    /// <summary>
    /// Wraps members in an assembly carrying <paramref name="markers"/> (<c>"PooledGC"</c>, <c>"NoGC"</c>, both, or none)
    /// and verifies it.
    /// </summary>
    public static VerificationResult VerifyAt(string members, VerifierOptions? options = null, params string[] markers)
        => Verify(WrapAt(members, markers), options);

    /// <summary>Compiles and verifies a whole compilation unit.</summary>
    public static VerificationResult Verify(string source, VerifierOptions? options = null)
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
        return AllocationVerifier.Verify(pe, pdb, options);
    }

    public static string Wrap(string members, bool noGC = true) => WrapAt(members, noGC ? ["NoGC"] : []);

    public static string WrapAt(string members, params string[] markers) => $$"""
        using System;
        using System.Buffers;
        using System.Collections;
        using System.Collections.Generic;
        using System.Linq;
        using KeenSharp;
        {{string.Concat(markers.Select(m => "[assembly: " + m + "]"))}}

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
            .Append(typeof(NoGCAttribute).Assembly.Location)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray();
    }
}
