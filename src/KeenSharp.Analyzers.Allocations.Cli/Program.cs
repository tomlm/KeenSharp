using System;
using System.IO;
using System.Linq;

namespace KeenSharp.Analyzers.Allocations.Cli;

/// <summary>
/// keensharp-allocations: checks the code a compiled assembly marks [AllocationFree] for GC allocations and prints each
/// one as an MSBuild-format warning.
/// Exit codes: 0 when the assembly was read (with or without warnings), 2 for bad usage or an unreadable assembly.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage: keensharp-allocations <assembly> [options]

        Reports GC allocations, as warnings, in the code the assembly marks [AllocationFree]: members, types, or the
        whole assembly with [assembly: AllocationFree]. [AllocationFree(false)] leaves a member or type out.

        Options:
          --ref <path>         A referenced assembly or a directory of them (repeatable).
          --refs-file <path>   A file listing referenced assemblies, one path per line.
          --all                Check every method body, as if the assembly were marked [assembly: AllocationFree].
          --quiet              Print only warnings.
          -h, --help           Show this help.
        """;

    public static int Main(string[] args)
    {
        string? assemblyPath = null;
        var options = new AllocationAnalyzerOptions();
        var quiet = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h" or "--help":
                    Console.WriteLine(Usage);
                    return 0;
                case "--ref" when i + 1 < args.Length:
                    options.References.Add(args[++i]);
                    break;
                case "--refs-file" when i + 1 < args.Length:
                    foreach (var line in File.ReadAllLines(args[++i]).Select(l => l.Trim()).Where(l => l.Length > 0))
                    {
                        options.References.Add(line);
                    }

                    break;
                case "--all":
                    options.CheckAll = true;
                    break;
                case "--quiet":
                    quiet = true;
                    break;
                default:
                    if (args[i].StartsWith('-') || assemblyPath is not null)
                    {
                        Console.Error.WriteLine("keensharp-allocations: unexpected argument '" + args[i] + "'.");
                        Console.Error.WriteLine(Usage);
                        return 2;
                    }

                    assemblyPath = args[i];
                    break;
            }
        }

        if (assemblyPath is null)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        AllocationAnalysis result;
        try
        {
            result = AllocationAnalyzer.Analyze(assemblyPath, options);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{assemblyPath}: error {Rules.KS000_UnreadableAssembly.Id}: cannot read the assembly: {ex.Message}");
            return 2;
        }

        foreach (var violation in result.Violations)
        {
            Console.WriteLine(violation.ToMSBuildString(assemblyPath));
        }

        if (!quiet)
        {
            var name = Path.GetFileName(assemblyPath);
            Console.WriteLine(result.WasChecked
                ? $"keensharp-allocations: {name}: {result.MethodsChecked} [AllocationFree] methods checked, {result.Violations.Count} warning(s), {result.PoolCalls} allocator or pool call(s)."
                : $"keensharp-allocations: {name} marks nothing [AllocationFree]; nothing to check.");
        }

        return 0;
    }
}
