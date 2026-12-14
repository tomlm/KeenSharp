using System;
using System.Globalization;

namespace KeenSharp.Testing;

/// <summary>A callback that works on caller-owned state by reference, so the test needs no closure.</summary>
/// <typeparam name="TState">The state passed through, often a struct holding the object under test.</typeparam>
public delegate void RefAction<TState>(ref TState state);

/// <summary>Thrown when code that should not allocate does.</summary>
public sealed class AllocationAssertException : Exception
{
    /// <summary>Creates the exception.</summary>
    public AllocationAssertException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Asserts that code makes no GC allocations, using <see cref="GC.GetAllocatedBytesForCurrentThread"/>. The body
/// runs a few times first, so one-time costs (JIT, static constructors, lazy caches) are not counted.
/// </summary>
/// <remarks>
/// The delegate is created by the caller before measuring starts, so a lambda's own allocation is not counted.
/// Only allocations on the calling thread are seen.
/// </remarks>
public static class AllocAssert
{
    /// <summary>Warm-up runs before measuring, by default.</summary>
    public const int DefaultWarmup = 3;

    /// <summary>Measured runs, by default.</summary>
    public const int DefaultIterations = 10;

    /// <summary>Asserts that <paramref name="body"/> allocates nothing.</summary>
    public static void Zero(Action body, int warmup = DefaultWarmup, int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(body);
        var bytes = Measure(body, warmup, iterations);
        if (bytes != 0)
        {
            throw Failure(bytes, iterations);
        }
    }

    /// <summary>Asserts that <paramref name="body"/> allocates nothing while working on <paramref name="state"/>.</summary>
    public static void Zero<TState>(ref TState state, RefAction<TState> body, int warmup = DefaultWarmup, int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(body);
        var bytes = Measure(ref state, body, warmup, iterations);
        if (bytes != 0)
        {
            throw Failure(bytes, iterations);
        }
    }

    /// <summary>The bytes <paramref name="body"/> allocates over <paramref name="iterations"/> runs, after warm-up.</summary>
    public static long Measure(Action body, int warmup = DefaultWarmup, int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(body);
        Validate(warmup, iterations);
        for (var i = 0; i < warmup; i++)
        {
            body();
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            body();
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    /// <summary>The bytes <paramref name="body"/> allocates over <paramref name="iterations"/> runs, after warm-up.</summary>
    public static long Measure<TState>(ref TState state, RefAction<TState> body, int warmup = DefaultWarmup, int iterations = DefaultIterations)
    {
        ArgumentNullException.ThrowIfNull(body);
        Validate(warmup, iterations);
        for (var i = 0; i < warmup; i++)
        {
            body(ref state);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < iterations; i++)
        {
            body(ref state);
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void Validate(int warmup, int iterations)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(warmup);
        ArgumentOutOfRangeException.ThrowIfLessThan(iterations, 1);
    }

    private static AllocationAssertException Failure(long bytes, int iterations)
        => new(string.Format(
            CultureInfo.InvariantCulture,
            "Expected no GC allocations, but {0} bytes were allocated over {1} run(s) (about {2} per run).",
            bytes,
            iterations,
            bytes / iterations));
}
