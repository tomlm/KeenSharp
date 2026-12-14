using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KeenSharp.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace KeenSharp.Compiler.Cli;

/// <summary>
/// keensharp: lowers <c>.ks</c> files to C# for the build, and prints Keen# diagnostics in MSBuild format.
/// Exit codes: 0 success, 1 Keen# errors, 2 bad usage or an unreadable file.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage: keensharp compile [options] <file.ks>...

        Lowers .ks files to C#: one <name>.ks.cs per file in the output directory, with #line directives that map
        the code back to the .ks source. Keen# errors are printed as "file(line,col): error KEEN0xx: message".

        Options:
          --out <dir>              Where to write the .ks.cs files (required).
          --ref <path>             A referenced assembly (repeatable).
          --refs-file <path>       A file listing referenced assemblies, one per line.
          --cs <path>              Another C# file of the project, for binding (repeatable).
          --cs-file <path>         A file listing the project's other C# files, one per line.
          --lang-version <v>       The C# language version (default: latest).
          --define <symbols>       Preprocessor symbols, separated by ';' or ',' (repeatable).
          --nullable <setting>     enable, disable, warnings or annotations (default: enable).
          --unsafe                 Allow unsafe code.
          --arena-checks           Write the debug check on arena objects (a generation per object, checked at
                                   each member access; KeenSharpArenaChecks, on in Debug builds).
          @<file>                  Read more arguments from a file, one per line.
          -h, --help               Show this help.
        """;

    public static int Main(string[] args)
    {
        try
        {
            return Run(ExpandResponseFiles(args));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.WriteLine("keensharp : error KEEN000: " + ex.Message);
            return 2;
        }
    }

    private static int Run(List<string> args)
    {
        if (args.Count == 0 || args[0] is "-h" or "--help")
        {
            Console.WriteLine(Usage);
            return args.Count == 0 ? 2 : 0;
        }

        if (args[0] != "compile")
        {
            return Fail($"unknown command '{args[0]}'; use 'keensharp compile'.");
        }

        string? outDir = null;
        var inputs = new List<string>();
        var references = new List<string>();
        var csharp = new List<string>();
        var defines = new List<string>();
        var langVersion = LanguageVersion.Latest;
        var nullable = NullableContextOptions.Enable;
        var allowUnsafe = false;
        var arenaChecks = false;

        for (var i = 1; i < args.Count; i++)
        {
            var arg = args[i];
            string Value() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"'{arg}' needs a value.");
            switch (arg)
            {
                case "-h" or "--help":
                    Console.WriteLine(Usage);
                    return 0;
                case "--out":
                    outDir = Value();
                    break;
                case "--ref":
                    references.Add(Value());
                    break;
                case "--refs-file":
                    references.AddRange(ReadList(Value()));
                    break;
                case "--cs":
                    csharp.Add(Value());
                    break;
                case "--cs-file":
                    csharp.AddRange(ReadList(Value()));
                    break;
                case "--lang-version":
                    var version = Value();
                    if (!LanguageVersionFacts.TryParse(version, out langVersion))
                    {
                        // A version newer than this compiler's Roslyn (the SDK's can be ahead): parse as the newest it knows.
                        langVersion = LanguageVersion.Preview;
                    }

                    break;
                case "--define":
                    defines.AddRange(Value().Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--nullable":
                    var setting = Value();
                    if (!Enum.TryParse(setting, ignoreCase: true, out nullable))
                    {
                        return Fail($"unknown nullable setting '{setting}'.");
                    }

                    break;
                case "--unsafe":
                    allowUnsafe = true;
                    break;
                case "--arena-checks":
                    arenaChecks = true;
                    break;
                default:
                    if (arg.StartsWith('-'))
                    {
                        return Fail($"unknown option '{arg}'.");
                    }

                    inputs.Add(arg);
                    break;
            }
        }

        if (outDir is null || inputs.Count == 0)
        {
            return Fail("'compile' needs --out <dir> and at least one .ks file.");
        }

        var duplicate = inputs.GroupBy(KeenOutput.OutputFileName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            return Fail($"{string.Join(" and ", duplicate)} would both be lowered to '{duplicate.Key}'. Rename one: .ks file names must be unique in a project.");
        }

        var parseOptions = new CSharpParseOptions(langVersion, preprocessorSymbols: defines);
        var options = new KeenCompileOptions
        {
            ArenaChecks = arenaChecks,
            ParseOptions = parseOptions,
            CompilationOptions = new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: nullable, allowUnsafe: allowUnsafe),
        };
        foreach (var reference in references.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            options.References.Add(MetadataReference.CreateFromFile(reference));
        }

        foreach (var path in csharp.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            using var stream = File.OpenRead(path);
            options.CSharpTrees.Add(CSharpSyntaxTree.ParseText(SourceText.From(stream), parseOptions, path));
        }

        var sources = inputs.Select(p => new KeenSource(p, File.ReadAllText(p))).ToList();
        var result = KeenCompiler.Compile(sources, options);
        foreach (var diagnostic in result.Diagnostics)
        {
            Console.WriteLine(Format(diagnostic));
        }

        Directory.CreateDirectory(outDir);
        foreach (var output in result.Outputs)
        {
            var path = Path.Combine(outDir, output.FileName);
            if (result.HasErrors)
            {
                // Don't leave stale output for the C# compiler to pick up.
                File.Delete(path);
                continue;
            }

            File.WriteAllText(path, output.Text);
        }

        return result.HasErrors ? 1 : 0;
    }

    /// <summary>MSBuild's canonical format, so the build turns the line into an error at the .ks location.</summary>
    private static string Format(Diagnostic diagnostic)
    {
        var severity = diagnostic.Severity switch
        {
            DiagnosticSeverity.Error => "error",
            DiagnosticSeverity.Warning => "warning",
            _ => "info",
        };
        var span = diagnostic.Location.GetLineSpan();
        var where = span.Path is { Length: > 0 }
            ? $"{span.Path}({span.StartLinePosition.Line + 1},{span.StartLinePosition.Character + 1})"
            : "keensharp ";
        return $"{where}: {severity} {diagnostic.Id}: {diagnostic.GetMessage()}";
    }

    private static int Fail(string message)
    {
        Console.WriteLine("keensharp : error KEEN000: " + message);
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private static IEnumerable<string> ReadList(string path)
        => File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0);

    private static List<string> ExpandResponseFiles(string[] args)
    {
        var expanded = new List<string>();
        foreach (var arg in args)
        {
            if (arg.StartsWith('@') && arg.Length > 1)
            {
                expanded.AddRange(ReadList(arg[1..]));
            }
            else
            {
                expanded.Add(arg);
            }
        }

        return expanded;
    }
}
