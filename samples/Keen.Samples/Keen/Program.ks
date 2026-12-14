// Runs each sample twice: the Keen# version (Keen/*.ks) and the idiomatic C# version (CSharp/*.cs). The output of the
// two halves is the same; the code that produces it is what differs.
using System;

namespace Keen.Samples;

public static class Program
{
    public static int Main()
    {
        Console.WriteLine("== Keen#");
        DropSample.Run();
        TakeSample.Run();
        BuilderSample.Run();
        RouterSample.Run();
        MessageSample.Run();

        Console.WriteLine("== C#");
        CSharp.DropSample.Run();
        CSharp.TakeSample.Run();
        CSharp.BuilderSample.Run();
        CSharp.RouterSample.Run();
        CSharp.MessageSample.Run();

        Console.WriteLine("done");
        return 0;
    }
}
