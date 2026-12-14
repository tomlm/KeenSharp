using BenchmarkDotNet.Running;

namespace CellBuffer.Benchmarks;

internal static class Program
{
    // dotnet run -c Release --project benchmarks/CellBuffer.Benchmarks -- --filter "*"
    public static void Main(string[] args) => BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
}
