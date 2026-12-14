// Pattern #1, RAII / Drop: an owned value is dropped at the end of its scope, in reverse declaration order, on every
// path out, including an exception. No 'using', no try/finally, no Dispose call.
using System;

namespace Keen.Samples;

/// <summary>A guard that reports when it is dropped, like a Rust type with a Drop impl.</summary>
public class Guard
{
    private readonly string _name;

    public Guard(string name)
    {
        _name = name;
        Console.WriteLine("  lock " + _name);
    }

    // A hand-written Dispose is the type's Drop: the compiler still adds the field drops after it.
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
            var outer = new Guard("outer");
            var inner = new Guard("inner");
            Console.WriteLine("  working");
        }

        Console.WriteLine("#1 drop: an exception still drops");
        try
        {
            var held = new Guard("held");
            Fail();
        }
        catch (InvalidOperationException e)
        {
            Console.WriteLine("  caught: " + e.Message);
        }
    }

    private static void Fail() => throw new InvalidOperationException("boom");
}
