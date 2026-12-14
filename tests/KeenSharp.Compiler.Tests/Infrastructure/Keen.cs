using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading.Tasks;
using KeenSharp.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Emit;
using Patina;

namespace KeenSharp.Compiler.Tests.Infrastructure;

/// <summary>
/// Runs <c>.ks</c> text through the Keen# compiler and then through Roslyn, in memory, the way the build does:
/// lowered files plus the project's C# files, the same references, Patina strict over the result.
/// </summary>
internal static class Keen
{
    /// <summary>The path test <c>.ks</c> files get; <c>#line</c> directives and diagnostics use it.</summary>
    public const string FileName = "Test.ks";

    public static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest);

    private static readonly Lazy<ImmutableArray<DiagnosticAnalyzer>> s_patina = new(LoadPatina);
    private static readonly Lazy<(Dictionary<string, ReportDiagnostic> Severities, Dictionary<string, string> Options)> s_strict = new(LoadStrictConfig);

    public static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Where(p => Path.GetFileName(p).StartsWith("System.", StringComparison.Ordinal) || Path.GetFileName(p) is "netstandard.dll" or "mscorlib.dll")
        .Append(typeof(Pool<>).Assembly.Location)
        .Append(typeof(KeenSharp.Native.NativeArena).Assembly.Location)
        .Append(typeof(AllocationFreeAttribute).Assembly.Location)
        .Append(typeof(OwnedAttribute).Assembly.Location)
        .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
        .ToArray();

    /// <summary>Lowers one <c>.ks</c> file (with optional C# files alongside).</summary>
    public static KeenCompileResult Lower(string keen, params string[] csharp)
        => Lower([new KeenSource(FileName, keen)], csharp);

    public static KeenCompileResult Lower(IReadOnlyList<KeenSource> keen, params string[] csharp)
        => Lower(keen, arenaChecks: false, csharp);

    /// <summary>Lowers, with or without the debug check on arena objects (<see cref="KeenCompileOptions.ArenaChecks"/>).</summary>
    public static KeenCompileResult Lower(IReadOnlyList<KeenSource> keen, bool arenaChecks, params string[] csharp)
    {
        var options = new KeenCompileOptions { ParseOptions = ParseOptions, ArenaChecks = arenaChecks };
        foreach (var reference in References)
        {
            options.References.Add(reference);
        }

        for (var i = 0; i < csharp.Length; i++)
        {
            options.CSharpTrees.Add(CSharpSyntaxTree.ParseText(csharp[i], ParseOptions, $"Other{i}.cs"));
        }

        return KeenCompiler.Compile(keen, options);
    }

    /// <summary>The lowered text of a single <c>.ks</c> file, asserting there were no Keen# errors.</summary>
    public static string LowerText(string keen, params string[] csharp)
    {
        var result = Lower(keen, csharp);
        Assert.False(result.HasErrors, "Keen# errors: " + string.Join("; ", result.Diagnostics));
        return result.Outputs.Single().Text;
    }

    /// <summary>Lowers, then compiles the lowered code with Roslyn. Fails on Keen# or C# errors.</summary>
    public static Built Build(string keen, params string[] csharp) => Build(keen, arenaChecks: false, csharp);

    /// <summary>Lowers (with or without the debug check on arena objects), then compiles the lowered code with Roslyn.</summary>
    public static Built Build(string keen, bool arenaChecks, params string[] csharp)
    {
        var result = Lower([new KeenSource(FileName, keen)], arenaChecks, csharp);
        Assert.False(result.HasErrors, "Keen# errors: " + string.Join("; ", result.Diagnostics));
        var trees = result.Outputs
            .Select(o => CSharpSyntaxTree.ParseText(o.Text, ParseOptions, Path.Combine("obj", o.FileName), System.Text.Encoding.UTF8))
            .Concat(csharp.Select((c, i) => CSharpSyntaxTree.ParseText(c, ParseOptions, $"Other{i}.cs", System.Text.Encoding.UTF8)))
            .ToList();
        var compilation = CSharpCompilation.Create(
            "KeenTest" + Guid.NewGuid().ToString("N"),
            trees,
            References,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable,
                optimizationLevel: OptimizationLevel.Debug,
                allowUnsafe: true,
                specificDiagnosticOptions: s_strict.Value.Severities));
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0,
            "Lowered code does not compile:\n" + string.Join("\n", errors) + "\n\n" + string.Join("\n\n", result.Outputs.Select(o => o.Text)));
        return new Built(result, compilation);
    }

    /// <summary>Patina's diagnostics on the lowered code, in strict mode (warnings raised to errors, every disposable tracked).</summary>
    public static async Task<ImmutableArray<Diagnostic>> PatinaAsync(Built built)
    {
        var options = new AnalyzerOptions([], new StrictOptionsProvider(s_strict.Value.Options));
        var diagnostics = await built.Compilation.WithAnalyzers(s_patina.Value, options).GetAnalyzerDiagnosticsAsync();
        return [.. diagnostics.Where(d => d.Severity != DiagnosticSeverity.Hidden && d.Severity != DiagnosticSeverity.Info)];
    }

    /// <summary>"PAT002 Test.ks:12" for each diagnostic, using the mapped (<c>#line</c>) location.</summary>
    public static string[] Describe(IEnumerable<Diagnostic> diagnostics)
        => [.. diagnostics.Select(d =>
        {
            var span = d.Location.GetMappedLineSpan();
            return $"{d.Id} {span.Path}:{span.StartLinePosition.Line + 1}";
        })];

    /// <summary>Emits the lowered assembly, loads it in a collectible context and calls a static method.</summary>
    public static object? Run(Built built, string type, string method, params object?[] args)
    {
        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var emit = built.Compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        pe.Position = 0;
        pdb.Position = 0;
        var context = new AssemblyLoadContext("keen-test", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(pe, pdb);
            var target = assembly.GetType(type, throwOnError: true)!;
            try
            {
                return target.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args);
            }
            catch (TargetInvocationException e) when (e.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>Emits the lowered assembly with a portable PDB, for the allocation analyzer and PDB tests.</summary>
    public static (MemoryStream Pe, MemoryStream Pdb) Emit(Built built)
    {
        var pe = new MemoryStream();
        var pdb = new MemoryStream();
        var emit = built.Compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
        Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        pe.Position = 0;
        pdb.Position = 0;
        return (pe, pdb);
    }

    private static ImmutableArray<DiagnosticAnalyzer> LoadPatina()
    {
        var assembly = Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "analyzers", "Patina.Analyzers.dll"));
        return [.. assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(DiagnosticAnalyzer).IsAssignableFrom(t))
            .Select(t => (DiagnosticAnalyzer)Activator.CreateInstance(t)!)];
    }

    /// <summary>Reads Patina.Strict.globalconfig, the file PatinaStrict=true passes to the compiler.</summary>
    private static (Dictionary<string, ReportDiagnostic>, Dictionary<string, string>) LoadStrictConfig()
    {
        var severities = new Dictionary<string, ReportDiagnostic>();
        var options = new Dictionary<string, string>();
        foreach (var raw in File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "analyzers", "Patina.Strict.globalconfig")))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || !line.Contains('='))
            {
                continue;
            }

            var key = line[..line.IndexOf('=')].Trim();
            var value = line[(line.IndexOf('=') + 1)..].Trim();
            if (key.StartsWith("dotnet_diagnostic.", StringComparison.Ordinal) && key.EndsWith(".severity", StringComparison.Ordinal))
            {
                severities[key["dotnet_diagnostic.".Length..^".severity".Length]] = value == "error" ? ReportDiagnostic.Error : ReportDiagnostic.Warn;
            }
            else if (key != "is_global")
            {
                options[key] = value;
            }
        }

        return (severities, options);
    }

    private sealed class StrictOptionsProvider(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        private readonly Options _options = new(values);

        public override AnalyzerConfigOptions GlobalOptions => _options;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _options;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => _options;

        private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, out string value) => values.TryGetValue(key, out value!);
        }
    }
}

/// <summary>A lowered and compiled <c>.ks</c> program.</summary>
internal sealed record Built(KeenCompileResult Keen, CSharpCompilation Compilation)
{
    public string Text => Keen.Outputs[0].Text;
}
