using System.Linq;
using KeenSharp.Analyzers.Allocations.Tests.Infrastructure;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.Compiler;
using static KeenSharp.Analyzers.Allocations.Tests.Infrastructure.ResultAssert;

namespace KeenSharp.Analyzers.Allocations.Tests;

public class KS001_NewReferenceTypeTests
{
    [Fact]
    public void New_Class_Reports()
        => Ids(CheckMembers("""
            public int M() => new List<int>().Count;
            """), "KS001");

    [Fact]
    public void New_Struct_Is_Clean()
        => Clean(CheckMembers("""
            public struct P { public int X; public P(int x) { X = x; } }
            public int M() => new P(3).X + new Span<int>().Length + new DateTime(2026, 1, 1).Day;
            """));

    [Fact]
    public void Throw_New_Exception_Is_Clean()
        => Clean(CheckMembers("""
            public int M(int x) => x >= 0 ? x : throw new ArgumentOutOfRangeException(nameof(x), "must not be negative");
            """));

    [Fact]
    public void Exception_Created_Without_Throw_Reports()
        => Ids(CheckMembers("""
            public Exception M() => new InvalidOperationException();
            """), "KS001");

    [Fact]
    public void Capturing_Lambda_Reports_Closure_And_Delegate()
    {
        var result = CheckMembers("""
            public int M(int[] items, int limit)
            {
                Func<int, bool> under = i => i < limit;
                return under(items[0]) ? 1 : 0;
            }
            """);
        Ids(result, "KS001", "KS001");
        Assert.Contains("closure", result.Violations[0].Message);
        Assert.Contains("delegate", result.Violations[1].Message);
    }

    [Fact]
    public void Method_Group_Delegate_Reports()
        => Ids(CheckMembers("""
            static int Twice(int x) => x * 2;
            public Func<int, int> M() => Twice;
            """), "KS001");

    [Fact]
    public void Iterator_Reports_State_Machine()
    {
        var result = CheckMembers("""
            public IEnumerable<int> M() { yield return 1; }
            """);
        Ids(result, "KS001");
        Assert.Contains("state machine", result.Violations[0].Message);
        Assert.Equal("C.M", result.Violations[0].Member);
    }

    [Fact]
    public void Iterator_Body_Is_Checked_And_Named_After_The_Method()
    {
        var result = CheckMembers("""
            [AllocationFree(false)]
            static IEnumerable<int> Make() { yield return 1; }

            public IEnumerable<int> M()
            {
                var list = new List<int>();
                yield return list.Count;
            }
            """);
        Ids(result, "KS001", "KS001");
        Assert.All(result.Violations, v => Assert.Equal("C.M", v.Member));
        Assert.Contains("state machine", result.Violations[0].Message);
        Assert.Contains("List", result.Violations[1].Message);
    }

    [Fact]
    public void Static_Field_Initializer_Reports_In_Static_Constructor()
        => Ids(CheckMembers("""
            static readonly object Gate = new object();
            """), "KS001");
}

public class KS002_BoxTests
{
    [Fact]
    public void Box_To_Object_Reports()
        => Ids(CheckMembers("""
            public object M(int x) => x;
            """), "KS002");

    [Fact]
    public void Box_To_Interface_Reports()
        => Ids(CheckMembers("""
            public int M(int x) { IComparable c = x; return c.CompareTo(null); }
            """), "KS002");

    [Fact]
    public void Generic_Null_Check_Is_Clean()
        => Clean(CheckMembers("""
            public bool M<T>(T value) => value == null;
            public bool N<T>(T value) => value is null;
            """));

    [Fact]
    public void Constrained_Call_On_Type_Parameter_Is_Clean()
        => Clean(CheckMembers("""
            public int M<T>(T value) where T : IComparable<T> => value.CompareTo(value) + value.GetHashCode();
            """));

    [Fact]
    public void Type_Parameter_To_Object_Reports()
        => Ids(CheckMembers("""
            public object? M<T>(T value) => value;
            """), "KS002");
}

public class KS003_NewArrayTests
{
    [Fact]
    public void New_Array_Reports()
        => Ids(CheckMembers("""
            public int M() => new int[4].Length;
            """), "KS003");

    [Fact]
    public void Stackalloc_And_Constant_Span_Are_Clean()
        => Clean(CheckMembers("""
            public int M()
            {
                Span<int> buffer = stackalloc int[4];
                ReadOnlySpan<byte> table = new byte[] { 1, 2, 3 };
                Span<int> inline = [1, 2, 3];
                return buffer.Length + table[0] + inline[2];
            }
            """));

    [Fact]
    public void Params_Call_With_Arguments_Reports()
        => Ids(CheckMembers("""
            static int Sum(params int[] values) => values.Length;
            public int M() => Sum(1, 2, 3);
            """), "KS003");

    [Fact]
    public void Params_Span_Call_Is_Clean()
        => Clean(CheckMembers("""
            static int Sum(params ReadOnlySpan<int> values) => values.Length;
            public int M() => Sum(1, 2, 3);
            """));
}

public class KS004_AllocatingCallTests
{
    [Fact]
    public void String_Concat_Reports()
        => Ids(CheckMembers("""
            public string M(string a, string b) => a + b;
            """), "KS004");

    [Fact]
    public void Interpolated_String_Reports()
        => Ids(CheckMembers("""
            public string M(int a) => $"{a}";
            """), "KS004");

    [Fact]
    public void Interpolated_String_Literal_Part_Also_Warns()
        => Ids(CheckMembers("""
            public string M(int a) => $"{a} items";
            """), "KS005", "KS004");

    [Fact]
    public void ToString_Reports()
        => Ids(CheckMembers("""
            public string M(int a) => a.ToString();
            """), "KS004");

    [Fact]
    public void Span_ToArray_Reports()
        => Ids(CheckMembers("""
            public int M(ReadOnlySpan<int> s) => s.ToArray().Length;
            """), "KS004");

    [Fact]
    public void Linq_Reports()
        => Ids(CheckMembers("""
            public int M(IEnumerable<int> items) => items.Count();
            """), "KS004");

    [Fact]
    public void Span_Apis_Are_Clean()
        => Clean(CheckMembers("""
            public int M(Span<int> s, ReadOnlySpan<char> text)
            {
                s.Fill(1);
                s.Sort();
                return s.IndexOf(1) + text.Trim().Length + (int.TryParse(text, out var n) ? n : 0);
            }
            """));
}

public class KS005_StringLiteralTests
{
    [Fact]
    public void Literal_Reports_As_Warning()
    {
        var result = CheckMembers("""
            public int M() => "hello".Length;
            """);
        Ids(result, "KS005");
        Assert.Equal(Severity.Warning, result.Violations[0].Rule.Severity);
    }

    [Fact]
    public void Literal_In_Throw_Path_Is_Clean()
        => Clean(CheckMembers("""
            public void M(object? value, int count)
            {
                ArgumentNullException.ThrowIfNull(value);
                if (count < 0) throw new ArgumentOutOfRangeException(nameof(count), "negative");
            }
            """));

    [Fact]
    public void Utf8_Literal_Is_Clean()
        => Clean(CheckMembers("""
            public int M() => "hello"u8.Length;
            """));
}

public class SeverityTests
{
    [Fact]
    public void Every_Allocation_Rule_Is_A_Warning()
        => Assert.All(Rules.All, r => Assert.Equal(Severity.Warning, r.Severity));

    [Fact]
    public void The_Rules_Are_KS001_To_KS005()
        => Assert.Equal(["KS001", "KS002", "KS003", "KS004", "KS005"], Rules.All.Select(r => r.Id).ToArray());
}
