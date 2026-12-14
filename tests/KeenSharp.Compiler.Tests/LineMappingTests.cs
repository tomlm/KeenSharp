using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using KeenSharp.Compiler.Tests.Infrastructure;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace KeenSharp.Compiler.Tests;

/// <summary>
/// <c>#line</c> mapping: compiler errors, sequence points (debugger stepping) and stack traces in lowered code point at
/// the <c>.keen</c> file and line. Patina's diagnostics are covered in <see cref="DiagnosticTests"/>.
/// </summary>
public class LineMappingTests
{
    // Line numbers below refer to this text.
    private const string Program = """
        using System;
        using KeenSharp;

        public class Res
        {
        }

        public static class T
        {
            static void Keep(Res r) { }

            public static int Run(bool fail)
            {
                var a = new Res();
                var b = new Res();
                Keep(move a);
                if (fail)
                {
                    throw new InvalidOperationException("line 19");
                }
                return 1;
            }
        }
        """;

    [Fact]
    public void A_CSharp_Error_In_Keen_Code_Is_Reported_At_The_Keen_Line_And_Column()
    {
        // Line 15 is lowered (an owned local starts a try block above it); line 16 holds the error.
        var keen = Program.Replace("Keep(move a);", "Keep(move a); int x = \"no\";");
        var errors = CompileLowered(keen).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        var error = Assert.Single(errors);
        Assert.Equal("CS0029", error.Id);
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal("Test.keen", span.Path);
        Assert.Equal(16, span.StartLinePosition.Line + 1);
    }

    [Fact]
    public void An_Error_On_An_Unchanged_Line_Keeps_Its_Column()
    {
        var keen = Program.Replace("return 1;", "return \"one\";");
        var error = Assert.Single(CompileLowered(keen).GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var span = error.Location.GetMappedLineSpan();
        Assert.Equal(21, span.StartLinePosition.Line + 1);
        Assert.Equal(keen.Split('\n')[20].IndexOf('"'), span.StartLinePosition.Character);
    }

    [Fact]
    public void Sequence_Points_Are_In_The_Keen_File()
    {
        var built = Keen.Build(Program);
        var (pe, pdb) = Keen.Emit(built);
        using (pe)
        using (pdb)
        {
            var points = SequencePoints(pe, pdb, "Run");
            var visible = points.Where(p => !p.IsHidden).ToList();
            Assert.All(visible, p => Assert.Equal("Test.keen", p.Document));

            // Each statement (and the if block's brace) in order, then the two drops and the method's closing brace,
            // all on line 22: the end of the scope.
            var lines = visible.Select(p => p.StartLine).ToList();
            Assert.Equal([13, 14, 15, 16, 17, 18, 19, 21], lines.TakeWhile(l => l < 22));
            Assert.Equal([22, 22, 22], lines.SkipWhile(l => l < 22));

            // The try/finally scaffolding the lowering added is hidden from the debugger.
            Assert.Contains(points, p => p.IsHidden);
        }
    }

    [Fact]
    public void A_Stack_Trace_Points_At_The_Keen_Line()
    {
        var built = Keen.Build(Program);
        var exception = Assert.Throws<InvalidOperationException>(() => Keen.Run(built, "T", "Run", true));
        Assert.Contains("Test.keen:line 19", exception.StackTrace);
    }

    [Fact]
    public void Lowered_Code_Maps_Every_Line_It_Keeps()
    {
        // Every line of the .keen file whose text survives lowering unchanged maps back to itself.
        var lowered = Keen.LowerText(Program);
        var tree = CSharpSyntaxTree.ParseText(lowered, Keen.ParseOptions, "obj/Test.keen.cs");
        var keenLines = Program.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var text = tree.GetText();
        var checkedLines = 0;
        foreach (var line in text.Lines)
        {
            var content = line.ToString();
            if (content.TrimStart().StartsWith('#') || content.Trim().Length < 3)
            {
                continue;
            }

            var mapped = tree.GetMappedLineSpan(line.Span);
            if (!mapped.HasMappedPath)
            {
                continue;
            }

            var keenLine = mapped.StartLinePosition.Line;
            if (keenLine < keenLines.Length && keenLines[keenLine] == content)
            {
                checkedLines++;
            }
            else if (keenLines.Contains(content))
            {
                Assert.Fail($"'{content.Trim()}' maps to line {keenLine + 1}, but the .keen file has it elsewhere.\n{lowered}");
            }
        }

        Assert.True(checkedLines >= 8, $"Only {checkedLines} lines checked.\n{lowered}");
    }

    private static CSharpCompilation CompileLowered(string keen)
    {
        var result = Keen.Lower(keen);
        Assert.False(result.HasErrors, string.Join("; ", result.Diagnostics));
        var tree = CSharpSyntaxTree.ParseText(result.Outputs[0].Text, Keen.ParseOptions, "obj/Test.keen.cs");
        return CSharpCompilation.Create("Mapped", [tree], Keen.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private sealed record Point(string Document, int StartLine, bool IsHidden);

    private static List<Point> SequencePoints(Stream pe, Stream pdb, string methodName)
    {
        using var peReader = new PEReader(pe, PEStreamOptions.LeaveOpen);
        var metadata = peReader.GetMetadataReader();
        using var provider = MetadataReaderProvider.FromPortablePdbStream(pdb, MetadataStreamOptions.LeaveOpen);
        var pdbReader = provider.GetMetadataReader();
        var method = metadata.MethodDefinitions.Single(h => metadata.GetString(metadata.GetMethodDefinition(h).Name) == methodName);
        var debug = pdbReader.GetMethodDebugInformation(MetadataTokens.MethodDebugInformationHandle(MetadataTokens.GetRowNumber(method)));
        return [.. debug.GetSequencePoints().Select(p => new Point(
            p.Document.IsNil ? string.Empty : pdbReader.GetString(pdbReader.GetDocument(p.Document).Name),
            p.StartLine,
            p.IsHidden))];
    }
}
