using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using KeenSharp.Compiler.Tests.Infrastructure;
using KeenSharp.Analyzers.Allocations;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// Keen#'s own diagnostics (KEEN0xx) at <c>.ks</c> locations, and the ownership errors Patina reports on the lowered
/// code, mapped back to <c>.ks</c> lines through <c>#line</c>. Patina runs in strict mode, as the build runs it.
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
    public void KEEN001_Move_Of_An_Element_Of_A_List_Is_A_Property()
    {
        var code = """
            public static class T
            {
                public static Res M(System.Collections.Generic.List<Res> list) => take list[0];
            }
            """;
        Assert.Equal([At("KEEN001", code, "take", "take")], KeenErrors(code));
    }

    [Fact]
    public void New_Array_Without_An_Allocator_Is_Not_An_Error()
        => Assert.Empty(KeenErrors("""
            public static class T
            {
                public static int M(Pool<int> pool)
                {
                    var a = new int[4];
                    var mine = new Pool<int>(capacity: 1, slotLength: 4);
                    var b = new int[4];
                    var c = new(pool) int[2];
                    var d = new(mine) int[2];
                    return a.Length + b.Length + c.Length + d.Length;
                }
            }
            """));

    /// <summary>
    /// KEEN004 is retired: a <c>[ConsumesThis]</c> call needs no <c>move</c> on its receiver (Patina moves it), and
    /// <c>(move c).Build()</c> still compiles. All three forms are quiet under Patina.
    /// </summary>
    [Fact]
    public async Task A_Consuming_Call_Needs_No_Move_On_Its_Receiver()
    {
        var code = """
            public class Builder
            {
                [Patina.ConsumesThis] public int Build() => 1;
            }

            public static class T
            {
                public static int M()
                {
                    var b = new Builder();
                    var c = new Builder();
                    var ok = (move c).Build() + new Builder().Build();
                    return b.Build() + ok;
                }
            }
            """;
        Assert.Empty(KeenErrors(code));
        Assert.Empty(await PatinaAsync(code));
    }

    [Fact]
    public void Move_This_In_A_Declaration_Is_KEEN001_Pointing_At_ConsumesThis()
    {
        var code = """
            public class Builder
            {
                public int Build(move this) => 1;
            }
            """;
        Assert.Equal([At("KEEN001", code, "Build(move this)", "move this")], KeenErrors(code));
        var message = Keen.Lower(Types + code).Diagnostics.Single().GetMessage();
        Assert.Equal("'move this' was replaced by the [ConsumesThis] attribute: write '[ConsumesThis] public R Build()' (with 'using Patina;').", message);
    }

    /// <summary>
    /// KEEN005 (two allocators serving one type) is retired: allocations name their allocator, so two pools of one type
    /// in a scope are just two locals or fields.
    /// </summary>
    [Fact]
    public void Two_Allocators_Of_One_Type_Are_Not_An_Error()
        => Assert.Empty(KeenErrors("""
            public class C
            {
                Pool<int> small = new(capacity: 1, slotLength: 4);
                Pool<int> large = new(capacity: 1, slotLength: 64);

                public int M()
                {
                    var a = new(large) int[64];
                    var b = new(small) int[4];
                    var c = new int[4];
                    return a.Length + b.Length + c.Length;
                }
            }
            """));

    [Fact]
    public void KEEN011_Using_New_Was_Removed_At_Block_And_Class_Scope()
    {
        var code = """
            public class C
            {
                using new Pool<int>(capacity: 1);
                using Pool<int> named = new(capacity: 2);

                public void M()
                {
                    using new Arena();
                }
            }
            """;
        Assert.Equal(
            [At("KEEN011", code, "using new Pool<int>(capacity: 1);", "using"), At("KEEN011", code, "using Pool<int> named", "using"), At("KEEN011", code, "using new Arena();", "using")],
            KeenErrors(code));
        var messages = Keen.Lower(Types + code).Diagnostics.Select(d => d.GetMessage()).ToList();
        Assert.Contains("Declare the allocator as a field, 'private Pool<int> alloc = new(...);', and write 'new(alloc) T(...)' or 'new(alloc) T[n]' at each allocation from it.", messages[0]);
        Assert.Contains("Declare the allocator as a local, 'var alloc = new Arena(...);'", messages[2]);
    }

    [Fact]
    public void KEEN012_Uses_Allocator_Was_Removed()
    {
        var code = """
            public class Node
            {
                public static Node Make() uses allocator => new Node();
            }
            """;
        Assert.Equal([At("KEEN012", code, "uses allocator", "uses")], KeenErrors(code));
        Assert.Contains("'Make<TArena>(ref TArena arena, ...) where TArena : struct, IArena'", Keen.Lower(Types + code).Diagnostics.Single().GetMessage());
    }

    [Fact]
    public void New_From_Something_That_Is_Not_An_Allocator_Is_KEEN001()
    {
        var code = """
            public class Node
            {
            }

            public static class T
            {
                public static int M(int notAPool)
                {
                    var a = new(notAPool) int[4];
                    var n = new(notAPool) Node();
                    return a.Length;
                }
            }
            """;
        Assert.Equal([At("KEEN001", code, "new(notAPool) int[4]", "new"), At("KEEN001", code, "new(notAPool) Node()", "new")], KeenErrors(code));
    }

    [Fact]
    public void KEEN006_An_Owned_Array_Passed_To_An_Owning_Parameter_Without_Move()
    {
        var code = """
            public static class T
            {
                static void Keep(byte[] bytes) { }

                public static void M()
                {
                    var bytes = new byte[4];
                    Keep(bytes);
                }
            }
            """;
        Assert.Equal([At("KEEN006", code, "Keep(bytes)", "bytes)")], KeenErrors(code));
    }

    [Fact]
    public void KEEN008_Using_On_A_Value_Keen_Drops_Anyway_Is_Info()
    {
        var code = """
            public static class T
            {
                public static long M()
                {
                    using var stream = new System.IO.MemoryStream();
                    using var res = new Res();
                    return stream.Length;
                }
            }
            """;
        var result = Keen.Lower(Types + code);
        Assert.False(result.HasErrors);
        Assert.All(result.Diagnostics, d => Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Info, d.Severity));
        Assert.Equal(
            [At("KEEN008", code, "MemoryStream", "using"), At("KEEN008", code, "new Res", "using")],
            KeenErrors(code));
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
        => Assert.Equal([$"PAT002 Test.ks:{First + 6}"], await PatinaAsync("""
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
        => Assert.Equal([$"PAT003 Test.ks:{First + 6}"], await PatinaAsync("""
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
        => Assert.Equal([$"PAT002 Test.ks:{First + 5}"], await PatinaAsync("""
            public static class T
            {
                public static int M(Holder h, Res r)
                {
                    h.Set(move r);
                    return r.Value;
                }
            }
            """));

    /// <summary>
    /// An implicit copy is PAT010 at the copy. Both locals are owned, so both are dropped: the drop of 'a', which the
    /// copy moved without clearing it, is PAT002 at the end of its scope (it would dispose the value twice). Only a
    /// clearing move (<c>move a</c>, <c>Own.Move(ref a)</c>) makes that drop quiet.
    /// </summary>
    [Fact]
    public async Task Implicit_Copy_Of_An_Owned_Class_Is_PAT010_And_Its_Drop_Is_PAT002()
        => Assert.Equal([$"PAT010 Test.ks:{First + 5}", $"PAT002 Test.ks:{First + 7}"], await PatinaAsync("""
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
        => Assert.Equal([$"PAT012 Test.ks:{First + 6}"], await PatinaAsync("""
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

    /// <summary>Pattern #6 (consuming builder): using the builder after a consuming call is PAT002 at the use.</summary>
    [Fact]
    public async Task Use_After_A_Consuming_Call_Is_PAT002()
        => Assert.Equal([$"PAT002 Test.ks:{First + 12}"], await PatinaAsync("""
            public class Builder
            {
                [Patina.ConsumesThis] public Res Build() => new Res();
                public int Count => 1;
            }

            public static class T
            {
                public static int M()
                {
                    var b = new Builder();
                    var r = b.Build();
                    return b.Count + r.Value;
                }
            }
            """));

    /// <summary>An <c>in</c> parameter is a borrow: calling a <c>[ConsumesThis]</c> method on it is PAT028.</summary>
    [Fact]
    public async Task A_Consuming_Call_On_An_In_Parameter_Is_PAT028()
        => Assert.Equal([$"PAT028 Test.ks:{First + 8}"], await PatinaAsync("""
            public class Builder
            {
                [Patina.ConsumesThis] public int Build() => 1;
            }

            public static class T
            {
                public static int M(in Builder b)
                    => b.Build();
            }
            """));

    /// <summary>
    /// A fluent chain on a temporary is clean: the steps return 'this' (inferred [ReturnsThis]), so the temporary's
    /// ownership flows through them into the consuming call. The same steps on a variable are borrows of it.
    /// </summary>
    [Fact]
    public async Task A_Fluent_Chain_On_A_Temporary_Is_Clean()
        => Assert.Empty(await PatinaAsync("""
            public class Builder
            {
                private int _n;
                public Builder Step() { _n++; return this; }
                [Patina.ConsumesThis] public int Build() => _n;
            }

            public static class T
            {
                public static int M()
                {
                    var a = new Builder().Step().Step().Build();
                    var b = new Builder();
                    b.Step();
                    b.Step().Step();
                    var kept = new Builder().Step();
                    return a + b.Build() + kept.Build();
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
        var keen = Directory.GetFiles(Path.Combine(directory, "Keen"), "*.ks").Select(p => new KeenSource(p, File.ReadAllText(p))).ToList();
        Assert.NotEmpty(keen);

        // AssemblyInfo.cs, and the idiomatic C# versions in CSharp/ (Keen/Program.ks runs them too).
        var csharpPaths = Directory.GetFiles(directory, "*.cs").Concat(Directory.GetFiles(Path.Combine(directory, "CSharp"), "*.cs")).ToArray();
        var csharp = csharpPaths.Select(File.ReadAllText).ToArray();
        var result = Keen.Lower(keen, csharp);
        Assert.Empty(result.Diagnostics);

        var trees = result.Outputs
            .Select(o => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(o.Text, Keen.ParseOptions, o.FileName))
            .Concat(csharpPaths.Select(p => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(File.ReadAllText(p), Keen.ParseOptions, p)));
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Samples", trees, Keen.References,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: Microsoft.CodeAnalysis.NullableContextOptions.Enable));
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity >= Microsoft.CodeAnalysis.DiagnosticSeverity.Warning));

        // Patina checks the Keen# side. The C# side is plain C#, with Patina off (CSharp/.editorconfig).
        var csharpSide = Path.Combine(directory, "CSharp");
        Assert.Empty((await Keen.PatinaAsync(new Built(result, compilation)))
            .Where(d => !d.Location.GetMappedLineSpan().Path.StartsWith(csharpSide, StringComparison.OrdinalIgnoreCase)));
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The allocation analyzer on lowered code
    // -----------------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_Unmarked_Member_May_Allocate()
    {
        var built = Keen.Build("""
            using System.Collections.Generic;
            using KeenSharp;
            [assembly: AllocationFree]

            public static class T
            {
                [AllocationFree(false)]
                public static int Count()
                {
                    var list = new List<int> { 1, 2, 3 };
                    return list.Count;
                }
            }
            """);
        var (pe, pdb) = Keen.Emit(built);
        using (pe)
        using (pdb)
        {
            var result = AllocationAnalyzer.Analyze(pe, pdb);
            Assert.True(result.IsAssemblyMarked);
            Assert.Empty(result.Violations);
        }
    }

    [Fact]
    public void An_Allocation_In_Marked_Code_Is_A_Warning_At_The_Keen_Line()
    {
        var built = Keen.Build("""
            using System.Collections.Generic;
            [assembly: KeenSharp.AllocationFree]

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
            var violation = Assert.Single(AllocationAnalyzer.Analyze(pe, pdb).Violations);
            Assert.Equal("KS001", violation.Rule.Id);
            Assert.Equal(Severity.Warning, violation.Rule.Severity);
            Assert.Equal("Test.ks", violation.File);
            Assert.Equal(8, violation.Line);
        }
    }

    [Fact]
    public void Owned_Arrays_And_Allocators_Pass_The_Allocation_Check()
    {
        var built = Keen.Build("""
            using KeenSharp;
            [assembly: AllocationFree]

            public struct Line
            {
                public int[] Cells;
            }

            public class Grid
            {
                private Pool<int> _pool = new(capacity: 8, slotLength: 16);
                private Line[] _lines;

                [AllocationFree(false)]
                public Grid() { _lines = new Line[4]; }

                public void Fill(int i, int n) => _lines[i].Cells = new(_pool) int[n];

                public int Sum(int n)
                {
                    var scratch = new(_pool) int[n];
                    var total = 0;
                    for (var i = 0; i < n; i++)
                        total += scratch[i] + i;
                    return total;
                }
            }
            """);
        var (pe, pdb) = Keen.Emit(built);
        using (pe)
        using (pdb)
        {
            var result = AllocationAnalyzer.Analyze(pe, pdb);
            Assert.True(result.WasChecked);
            Assert.Empty(result.Violations);
            Assert.True(result.PoolCalls > 0);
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
