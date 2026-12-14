using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KeenSharp.Analyzers.Allocations;

namespace KeenSharp.Analyzers.Allocations.Cli;

/// <summary>
/// keensharp-allocations: checks a compiled assembly against its declared allocation level ([assembly: PooledGC] or
/// [assembly: NoGC]) and prints violations in MSBuild format.
/// Exit codes: 0 clean (or nothing to check), 1 errors found, 2 bad usage or an unreadable assembly.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage: keensharp-allocations <assembly> [options]

        Checks an assembly against the allocation level it declares:
          [assembly: PooledGC]  no new GC allocations in steady state; recognized managed pools are allowed.
          [assembly: NoGC]      no GC allocations at all; managed pools are rejected too (KS006).

        Options:
          --ref <path>         A referenced assembly or a directory of them (repeatable).
          --refs-file <path>   A file listing referenced assemblies, one path per line.
          --level <level>      The level the build expects (PooledGC or NoGC); fail with KS000 if the assembly
                               declares another level, or none.
          --all                Check an assembly that declares no level, at the PooledGC level.
          --quiet              Print only violations.
          -h, --help           Show this help.
        """;

    public static int Main(string[] args)
    {
        string? assemblyPath = null;
        var options = new VerifierOptions();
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
                case "--level" when i + 1 < args.Length:
                    if (!Enum.TryParse<VerificationLevel>(args[++i], ignoreCase: true, out var level) || level == VerificationLevel.None)
                    {
                        Console.Error.WriteLine("keensharp-allocations: unknown level '" + args[i] + "'; use PooledGC or NoGC.");
                        return 2;
                    }

                    options.ExpectedLevel = level;
                    break;
                case "--all":
                    options.RequireLevelMarker = false;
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

        VerificationResult result;
        try
        {
            result = AllocationVerifier.Verify(assemblyPath, options);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{assemblyPath}: error KS000: cannot read the assembly: {ex.Message}");
            return 2;
        }

        var name = Path.GetFileName(assemblyPath);
        if (!result.WasChecked)
        {
            foreach (var violation in result.Violations)
            {
                Console.WriteLine(violation.ToMSBuildString(assemblyPath));
            }

            if (!quiet && !result.HasErrors)
            {
                Console.WriteLine($"keensharp-allocations: {name} declares no level ([assembly: PooledGC] or [assembly: NoGC]); nothing to check.");
            }

            return result.HasErrors ? 1 : 0;
        }

        foreach (var violation in result.Violations)
        {
            Console.WriteLine(violation.ToMSBuildString(assemblyPath));
        }

        if (!quiet)
        {
            var errors = result.Violations.Count(v => v.Rule.Severity == Severity.Error);
            var warnings = result.Violations.Count - errors;
            Console.WriteLine(
                $"keensharp-allocations: {name} [{LevelText(result)}]: {result.MethodsChecked} methods checked, {errors} error(s), {warnings} warning(s), {result.AllowGCSites.Count} [AllowGC] site(s).");
            foreach (var site in result.AllowGCSites)
            {
                Console.WriteLine("  [AllowGC] " + site);
            }
        }

        return result.HasErrors ? 1 : 0;
    }

    private static string LevelText(VerificationResult result)
        => result.DeclaredLevel == VerificationLevel.None ? result.Level + ", unmarked (--all)" : result.Level.ToString();
}
