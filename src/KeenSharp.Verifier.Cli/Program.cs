using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using KeenSharp.Verifier;

namespace KeenSharp.Verifier.Cli;

/// <summary>
/// keensharp-verify: checks a compiled assembly for GC allocations and prints violations in MSBuild format.
/// Exit codes: 0 clean (or nothing to check), 1 errors found, 2 bad usage or an unreadable assembly.
/// </summary>
internal static class Program
{
    private const string Usage = """
        Usage: keensharp-verify <assembly> [options]

        Checks an assembly marked [assembly: NoGC] for GC allocations.

        Options:
          --ref <path>         A referenced assembly or a directory of them (repeatable).
          --refs-file <path>   A file listing referenced assemblies, one path per line.
          --all                Check the assembly even without [assembly: NoGC].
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
                case "--all":
                    options.RequireNoGCMarker = false;
                    break;
                case "--quiet":
                    quiet = true;
                    break;
                default:
                    if (args[i].StartsWith('-') || assemblyPath is not null)
                    {
                        Console.Error.WriteLine("keensharp-verify: unexpected argument '" + args[i] + "'.");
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
            result = NoGCVerifier.Verify(assemblyPath, options);
        }
        catch (Exception ex) when (ex is IOException or BadImageFormatException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"{assemblyPath}: error KS000: cannot read the assembly: {ex.Message}");
            return 2;
        }

        var name = Path.GetFileName(assemblyPath);
        if (!result.WasChecked)
        {
            if (!quiet)
            {
                Console.WriteLine($"keensharp-verify: {name} is not marked [assembly: NoGC]; nothing to check.");
            }

            return 0;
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
                $"keensharp-verify: {name}: {result.MethodsChecked} methods checked, {errors} error(s), {warnings} warning(s), {result.AllowGCSites.Count} [AllowGC] site(s).");
            foreach (var site in result.AllowGCSites)
            {
                Console.WriteLine("  [AllowGC] " + site);
            }
        }

        return result.HasErrors ? 1 : 0;
    }
}
