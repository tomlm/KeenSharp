using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using KeenSharp.Compiler.Tests.Infrastructure;
using KeenSharp.Verifier;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// Keen#'s own diagnostics (KEEN0xx) at <c>.keen</c> locations, and the ownership errors Patina reports on the lowered
/// code, mapped back to <c>.keen</c> lines through <c>#line</c>. Patina runs in strict mode, as the build runs it.
/// </summary>
public class DiagnosticTests
{
    private const string Types = """
        using System;
        using KeenSharp;

        public class Res
        {
            public int Value;
        }

        public class Holder
        {
            private Res? _value;
            public int Count { get; set; }
            public void Set(Res value) => _value = move value;
        }

        public static class S
        {
            public static void Keep(Res r) { }
        }

        """;

    // Types is 19 lines and a line break; the code under test starts on line 20.
    private const int First = 20;

    private static (string Id, int Line, int Column)[] KeenErrors(string code, params string[] csharp)
        => [.. Keen.Lower(Types + code, csharp).Diagnostics.Select(d =>
        {
            var span = d.Location.GetLineSpan();
            Assert.Equal(Keen.FileName, span.Path);
            return (d.Id, span.StartLinePosition.Line + 1, span.StartLinePosition.Character + 1);
        })];

    private static async Task<string[]> PatinaAsync(string code)
        => Keen.Describe(await Keen.PatinaAsync(Keen.Build(Types + code)));

    // -----------------------------------------------------------------------------------------------------------------
    // KEEN diagnostics
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>The 1-based line and column of <paramref name="token"/> on the line of <paramref name="code"/> containing <paramref name="lineText"/>.</summary>
    private static (string, int, int) At(string id, string code, string lineText, string token)
    {
        var lines = code.Split('\n');
        var index = Array.FindIndex(lines, l => l.Contains(lineText, StringComparison.Ordinal));
        Assert.True(index >= 0, lineText);
        return (id, First + index, lines[index].IndexOf(token, StringComparison.Ordinal) + 1);
    }

    [Fact]
    public void KEEN001_Move_Of_A_Call_Points_At_The_Move()
    {
        var code = """
            public static class T
            {
                static Res Make() => new Res();
                public static void M() => S.Keep(move Make());
            }
            """;
        Assert.Equal([At("KEEN001", code, "S.Keep", "move")], KeenErrors(code));
    }

    [Fact]
    public void KEEN001_Move_Of_A_Property_Points_At_The_Move()
    {
        var code = """
            public static class T
            {
                public static int M(Holder h) => move h.Count;
            }
            """;
        Assert.Equal([At("KEEN001", code, "move", "move")], KeenErrors(code));
    }

    [Fact]
    public void KEEN002_Take_Of_A_Local()
    {
        var code = """
            public static class T
            {
                public static void M()
                {
                    var r = new Res();
                    var s = take r;
                }
            }
            """;
        Assert.Equal([At("KEEN002", code, "take r", "take")], KeenErrors(code));
    }

    [Fact]
    public void KEEN006_An_Owned_Local_Passed_To_An_Owning_Parameter_Without_Move()
    {
        var code = """
            public static class T
            {
                public static void M()
                {
                    var r = new Res();
                    S.Keep(r);
                }
            }
            """;
        Assert.Equal([At("KEEN006", code, "S.Keep(r)", "r)")], KeenErrors(code));
    }

    [Fact]
    public void KEEN006_An_Owned_Parameter_Stored_In_A_Field_Without_Move()
    {
        var code = """
            public class Box
            {
                private Res? _r;
                public void Store(Res value) => _r = value;
                public void Move(Res value) => _r = move value;
            }
            """;
        Assert.Equal([At("KEEN006", code, "Store", "value;")], KeenErrors(code));
    }

    [Fact]
    public void KEEN007_Move_Into_A_Parameter_That_Only_Borrows()
    {
        var code = """
            public static class T
            {
                public static int M()
                {
                    var r = new Res();
                    return Other.Peek(move r);
                }
            }
            """;
        Assert.Equal(
            [At("KEEN007", code, "Peek", "move")],
            KeenErrors(code, "public static class Other { public static int Peek(Res r) => r.Value; }"));
    }

    [Fact]
    public void Correct_Code_Has_No_Keen_Diagnostics()
        => Assert.Empty(KeenErrors("""
            public static class T
            {
                public static int M(Holder h)
                {
                    var r = new Res();
                    h.Set(move r);
                    var s = new Res();
                    return Other.Peek(s);
                }
            }
            """, "public static class Other { public static int Peek(Res r) => r.Value; }"));

    // -----------------------------------------------------------------------------------------------------------------
    // Patina on the lowered code
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Pattern #2 (use after move) from patterns.md: an error at the line of the use.</summary>
    [Fact]
    public async Task Use_After_Move_Is_PAT002_At_The_Keen_Line()
        => Assert.Equal([$"PAT002 Test.keen:{First + 6}"], await PatinaAsync("""
            public static class T
            {
                public static int M()
                {
                    var a = new Res();
                    S.Keep(move a);
                    return a.Value;
                }
            }
            """));

    [Fact]
    public async Task Use_After_A_Conditional_Move_Is_PAT003_At_The_Keen_Line()
        => Assert.Equal([$"PAT003 Test.keen:{First + 6}"], await PatinaAsync("""
            public static class T
            {
                public static int M(bool send)
                {
                    var a = new Res();
                    if (send) S.Keep(move a);
                    return a.Value;
                }
            }
            """));

    [Fact]
    public async Task Use_Of_A_Moved_Parameter_Is_PAT002()
        => Assert.Equal([$"PAT002 Test.keen:{First + 5}"], await PatinaAsync("""
            public static class T
            {
                public static int M(Holder h, Res r)
                {
                    h.Set(move r);
                    return r.Value;
                }
            }
            """));

    [Fact]
    public async Task Implicit_Copy_Of_An_Owned_Class_Is_PAT010_At_The_Keen_Line_Only()
        => Assert.Equal([$"PAT010 Test.keen:{First + 5}"], await PatinaAsync("""
            public static class T
            {
                public static int M()
                {
                    var a = new Res();
                    var b = a;
                    return b.Value;
                }
            }
            """));

    [Fact]
    public async Task Moving_An_Owned_Local_Declared_Outside_A_Loop_Is_PAT012()
        => Assert.Equal([$"PAT012 Test.keen:{First + 6}"], await PatinaAsync("""
            public static class T
            {
                public static void M()
                {
                    var a = new Res();
                    for (var i = 0; i < 2; i++)
                        S.Keep(move a);
                }
            }
            """));

    [Fact]
    public async Task Correct_Code_Is_Quiet()
        => Assert.Empty(await PatinaAsync("""
            public static class T
            {
                static Res Make() { var r = new Res(); return r; }

                public static int M(Holder h, bool send, Pool<int> pool)
                {
                    var a = Make();
                    var b = new Res();
                    if (send) S.Keep(move a);
                    h.Set(move b);
                    var lease = pool.New();
                    var total = lease.Length;
                    for (var i = 0; i < 3; i++)
                    {
                        var c = new Res();
                        if (i == 1)
                        {
                            h.Set(move c);
                            continue;
                        }
                        total += c.Value;
                    }
                    return total;
                }
            }
            """));

    /// <summary>The samples, lowered and checked here too (the build checks them as well).</summary>
    [Fact]
    public async Task The_Samples_Are_Quiet()
    {
        var directory = Path.Combine(RepositoryRoot(), "samples", "Keen.Samples");
        var keen = Directory.GetFiles(directory, "*.keen").Select(p => new KeenSource(p, File.ReadAllText(p))).ToList();
        Assert.NotEmpty(keen);
        var csharp = Directory.GetFiles(directory, "*.cs").Select(File.ReadAllText).ToArray();
        var result = Keen.Lower(keen, csharp);
        Assert.Empty(result.Diagnostics);

        var trees = result.Outputs
            .Select(o => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(o.Text, Keen.ParseOptions, o.FileName))
            .Concat(csharp.Select(c => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(c, Keen.ParseOptions)));
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Samples", trees, Keen.References,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: Microsoft.CodeAnalysis.NullableContextOptions.Enable));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity >= Microsoft.CodeAnalysis.DiagnosticSeverity.Warning));
        Assert.Empty(await Keen.PatinaAsync(new Built(result, compilation)));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The verifier on lowered code
    // -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_Gc_Block_Passes_The_Verifier_And_Counts_As_An_AllowGC_Site()
    {
        var built = Keen.Build("""
            using System.Collections.Generic;
            [assembly: KeenSharp.PooledGC]

            public static class T
            {
                public static int Count()
                {
                    gc { var list = new List<int> { 1, 2, 3 }; }
                    return list.Count;
                }
            }
            """);
        var (pe, pdb) = Keen.Emit(built);
        using (pe)
        using (pdb)
        {
            var result = AllocationVerifier.Verify(pe, pdb);
            Assert.True(result.WasChecked);
            Assert.Empty(result.Violations);
            Assert.Equal(["T.Count: gc { } block (Test.keen:8)"], result.AllowGCSites);
        }
    }

    [Fact]
    public void An_Allocation_Outside_A_Gc_Block_Is_Reported_At_The_Keen_Line()
    {
        var built = Keen.Build("""
            using System.Collections.Generic;
            [assembly: KeenSharp.PooledGC]

            public static class T
            {
                public static int Count()
                {
                    var list = new List<int>();
                    return list.Count;
                }
            }
            """);
        var (pe, pdb) = Keen.Emit(built);
        using (pe)
        using (pdb)
        {
            var violation = Assert.Single(AllocationVerifier.Verify(pe, pdb).Violations);
            Assert.Equal("KS001", violation.Rule.Id);
            Assert.Equal("Test.keen", violation.File);
            Assert.Equal(8, violation.Line);
        }
    }

    internal static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "KeenSharp.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("KeenSharp.slnx not found above " + AppContext.BaseDirectory);
    }
}
