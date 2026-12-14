using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using KeenSharp.Compiler.Tests.Infrastructure;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// keensharp as the build runs it: out of process, and through KeenSharp.Build.targets in a real <c>dotnet build</c>.
/// </summary>
public class EndToEndTests
{
    private static readonly string Root = DiagnosticTests.RepositoryRoot();

    // tests/KeenSharp.Compiler.Tests/bin/<Configuration>/net10.0/
    private static readonly string Configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;

    private static readonly string CompilerPath = Path.Combine(Root, "src", "KeenSharp.Compiler.Cli", "bin", Configuration, "net10.0", "keensharp.dll");

    [Fact]
    public void Cli_Writes_The_Lowered_File()
    {
        var directory = NewDirectory();
        var keen = Path.Combine(directory, "App.keen");
        File.WriteAllText(keen, "public class Res { }\npublic static class P { public static void M() { var r = new Res(); } }\n");
        var (exit, output) = RunCli(directory, keen);

        Assert.True(exit == 0, output);
        var lowered = File.ReadAllText(Path.Combine(directory, "out", "App.keen.cs"));
        Assert.Contains($"#line 2 \"{keen}\"", lowered);
        Assert.Contains("r?.Dispose();", lowered);
    }

    [Fact]
    public void Cli_Prints_Errors_In_MSBuild_Format_And_Writes_Nothing()
    {
        var directory = NewDirectory();
        var keen = Path.Combine(directory, "Bad.keen");
        const string Line4 = "    public static void M() { var r = new Res(); var s = take r; }";
        File.WriteAllText(keen, "public class Res { }\npublic static class P\n{\n" + Line4 + "\n}\n");
        var (exit, output) = RunCli(directory, keen);

        Assert.Equal(1, exit);
        Assert.Contains($"{keen}(4,{Line4.IndexOf("take", StringComparison.Ordinal) + 1}): error KEEN002: 'take' moves a value out of a field, but 'r' is a local.", output);
        Assert.False(File.Exists(Path.Combine(directory, "out", "Bad.keen.cs")));
    }

    [Fact]
    public void Cli_Rejects_Two_Files_With_The_Same_Name()
    {
        var directory = NewDirectory();
        Directory.CreateDirectory(Path.Combine(directory, "a"));
        Directory.CreateDirectory(Path.Combine(directory, "b"));
        var first = Path.Combine(directory, "a", "Same.keen");
        var second = Path.Combine(directory, "b", "Same.keen");
        File.WriteAllText(first, "class A { }");
        File.WriteAllText(second, "class B { }");
        var (exit, output) = RunCli(directory, first, second);

        Assert.Equal(2, exit);
        Assert.Contains("error KEEN000", output);
    }

    /// <summary>
    /// A project with a .keen file, built with <c>dotnet build</c> through the repo's targets (as samples/Keen.Samples is):
    /// it builds, passes the opt-in allocation check, and runs; then a use after move fails the build with Patina's PAT002 at the .keen line; then a
    /// KEEN error does too. Each step rebuilds incrementally.
    /// </summary>
    [Fact]
    [Trait("Category", "EndToEnd")]
    public void Dotnet_Build_Lowers_Keen_Files_And_Reports_Errors_At_Keen_Lines()
    {
        var directory = NewDirectory();
        var project = Path.Combine(directory, "E2E.csproj");
        File.WriteAllText(project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
                <KeenSharpCheckAllocations>true</KeenSharpCheckAllocations>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{Path.Combine(Root, "src", "KeenSharp.Core", "KeenSharp.Core.csproj")}" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(directory, "AssemblyInfo.cs"), "[assembly: KeenSharp.AllocationFree]\n");
        var keen = Path.Combine(directory, "App.keen");
        const string App = """
            using System;
            using KeenSharp;

            public class Res
            {
                public int Value = 42;
            }

            public static class Program
            {
                static void Keep(Res r) { }

                [AllocationFree(false)]
                public static int Main()
                {
                    var r = new Res();
                    Console.WriteLine("value " + r.Value);
                    return 0;
                }
            }
            """;

        File.WriteAllText(keen, App);
        var (exit, output) = Run("dotnet", directory, "build", project, "-nologo", "-nodeReuse:false", "-v:n", $"-p:Configuration={Configuration}");
        Assert.True(exit == 0, output);
        Assert.Matches(@"keensharp-allocations: E2E\.dll: \d+ \[AllocationFree\] methods checked, 0 warning\(s\)", output);
        var dll = Path.Combine(directory, "bin", Configuration, "net10.0", "E2E.dll");
        var (runExit, runOutput) = Run("dotnet", directory, dll);
        Assert.True(runExit == 0, runOutput);
        Assert.Equal("value 42", runOutput.Trim());

        // Pattern #2: use after move.
        File.WriteAllText(keen, App.Replace("Console.WriteLine(\"value \" + r.Value);", "Keep(move r);\n        Console.WriteLine(\"value \" + r.Value);"));
        (exit, output) = Run("dotnet", directory, "build", project, "-nologo", "-nodeReuse:false", $"-p:Configuration={Configuration}");
        Assert.NotEqual(0, exit);
        Assert.Contains($"{keen}(18,", output);
        Assert.Contains("error PAT002: 'r' is used after it was moved", output);

        // A Keen# error: take on a local.
        File.WriteAllText(keen, App.Replace("Console.WriteLine(\"value \" + r.Value);", "var s = take r;"));
        (exit, output) = Run("dotnet", directory, "build", project, "-nologo", "-nodeReuse:false", $"-p:Configuration={Configuration}");
        Assert.NotEqual(0, exit);
        Assert.Contains($"{keen}(17,17): error KEEN002", output);
    }

    private static string NewDirectory()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "e2e", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static (int Exit, string Output) RunCli(string directory, params string[] keenFiles)
    {
        var references = Path.Combine(directory, "refs.txt");
        File.WriteAllLines(references, Keen.References.Select(r => r.Display!));
        return Run("dotnet", directory, [CompilerPath, "compile", "--out", Path.Combine(directory, "out"), "--refs-file", references, .. keenFiles]);
    }

    private static (int Exit, string Output) Run(string fileName, string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // The test host may run under MSBuild-related variables meant for itself; the nested build must not see them.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(name);
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromMinutes(5)))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{fileName} {string.Join(' ', arguments)} did not finish.");
        }

        return (process.ExitCode, stdout.Result + stderr.Result);
    }
}
