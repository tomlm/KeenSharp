// Pattern #1 in idiomatic C#: the type implements IDisposable, and every owner has to remember 'using'. The order and
// the exception path are right only because each 'using var' is there; leave one out and the code still compiles, and
// the lock is never released. Compare Keen/Drop.ks, where the compiler writes the drops.
using System;

namespace Keen.Samples.CSharp;

/// <summary>A guard that reports when it is disposed.</summary>
public sealed class Guard : IDisposable
{
    private readonly string _name;

    public Guard(string name)
    {
        _name = name;
        Console.WriteLine("  lock " + _name);
    }

    public void Dispose()
    {
        Console.WriteLine("  unlock " + _name);
    }
}

public static class DropSample
{
    public static void Run()
    {
        Console.WriteLine("#1 drop: at scope end, in reverse order");
        {
            using var outer = new Guard("outer");
            using var inner = new Guard("inner");
            Console.WriteLine("  working");
        }

        Console.WriteLine("#1 drop: an exception still drops");
        try
        {
            using var held = new Guard("held");
            Fail();
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine("  caught: " + e.Message);
        }
    }

    private static void Fail() => throw new InvalidOperationException("boom");
}
