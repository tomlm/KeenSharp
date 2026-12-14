using System;
using System.Collections.Generic;

namespace KeenSharp.Testing.Tests;

public class AllocAssertTests
{
    private struct Counter
    {
        public int Value;
    }

    [Fact]
    public void Zero_Passes_For_Allocation_Free_Code()
    {
        var counter = new Counter();
        AllocAssert.Zero(ref counter, static (ref Counter c) => c.Value++);
        Assert.Equal(AllocAssert.DefaultWarmup + AllocAssert.DefaultIterations, counter.Value);
    }

    [Fact]
    public void Zero_Fails_For_Allocating_Code()
    {
        var sink = new List<object>();
        var ex = Assert.Throws<AllocationAssertException>(() => AllocAssert.Zero(() => sink.Add(new object())));
        Assert.Contains("bytes were allocated", ex.Message);
    }

    [Fact]
    public void Warmup_Excludes_One_Time_Allocation()
    {
        List<int>? cache = null;
        AllocAssert.Zero(() => cache ??= new List<int>());
    }

    [Fact]
    public void Measure_Reports_Bytes()
    {
        var bytes = AllocAssert.Measure(static () => GC.KeepAlive(new byte[100]), iterations: 4);
        Assert.True(bytes >= 400, $"measured {bytes}");
    }

    [Fact]
    public void Invalid_Counts_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => AllocAssert.Measure(static () => { }, warmup: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => AllocAssert.Measure(static () => { }, iterations: 0));
    }
}
