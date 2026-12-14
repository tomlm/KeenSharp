# Keen#

**Keen#: C#, without a net.** A GC-free dialect of C# that compiles to ordinary .NET assemblies. Memory is
owned, borrowed and dropped under Rust-style rules the compiler checks, with scopes standing in for lifetime
annotations, and the result makes zero GC allocations. Any C# project can reference it as a normal NuGet package.

The full design is in [docs/design.md](docs/design.md).

## Status: milestone 1 spike

The first milestone adds no new syntax. It proves the zero-GC claim with plain C#, using:

- **[Patina](https://github.com/tomlm/Patina.NET) in strict mode** (`PatinaStrict=true`, Patina.NET 1.1+), so
  ownership mistakes are build errors.
- **An IL verifier** (`keensharp-verify`) that rejects GC allocations in any assembly marked
  `[assembly: NoGC]`: `new` of reference types, boxing, arrays, and allocating BCL calls. See
  [the rules](docs/rules/README.md).
- **One real workload rewritten under those rules:** the XTerm.NET terminal cell buffer. Results are in
  [docs/spike-results.md](docs/spike-results.md).

## Layout

```text
src/
  KeenSharp.Annotations/      [assembly: NoGC] and [AllowGC] (netstandard2.0)
  KeenSharp.Core/             Keen#'s core library (itself NoGC): IAllocator, NativeHeap, Arena, Pool<T>/Lease<T>,
                              and NativeMemoryManager<T> for Memory<T>-based APIs
  KeenSharp.Verifier/         the IL verifier (Mono.Cecil): rules KS001-KS005
  KeenSharp.Verifier.Cli/     keensharp-verify, MSBuild-format output
  KeenSharp.Build/            KeenSharp.Build.targets: PatinaStrict + run the verifier after compile
  KeenSharp.Testing/          AllocAssert: assert code makes no GC allocations
spike/
  CellBuffer.Baseline/        trimmed copy of the XTerm.NET buffer, allocation behavior unchanged
  CellBuffer.NoGC/            the rewrite: [assembly: NoGC], strict Patina, one native slab
  CellBuffer.Pooled/          the baseline's line-per-object shape, lines leased from a KeenSharp.Core Pool<T>
tests/
  KeenSharp.Verifier.Tests/   every rule and exemption, on code compiled in memory
  KeenSharp.Testing.Tests/
  KeenSharp.Core.Tests/       the allocators, their debug guards, and Patina's rules run over code using them
  CellBuffer.Tests/           shared behavior tests, a differential fuzzer, zero-allocation tests
benchmarks/
  CellBuffer.Benchmarks/      BenchmarkDotNet: baseline vs NoGC vs Pooled at 240x67
  CellBuffer.Footprint/       one implementation per process through a mixed workload, JIT or NativeAOT: CSV of
                              throughput, GC counts and process memory (run-footprint.ps1 tabulates repeated runs)
```

## Building

```shell
dotnet build KeenSharp.slnx      # CellBuffer.NoGC builds under strict Patina and the verifier
dotnet test KeenSharp.slnx
dotnet run -c Release --project benchmarks/CellBuffer.Benchmarks -- --filter "*"
pwsh benchmarks/CellBuffer.Footprint/run-footprint.ps1 -Runs 5 -Seconds 10
```

A project in this repo opts in with `<KeenSharpNoGC>true</KeenSharpNoGC>`, which references the annotations
and Patina, turns on strict mode, and runs the verifier after every compile. Violations show up as build
errors with source locations. For example, a `new List<int>()` planted in the NoGC spike gives:

```text
spike\CellBuffer.NoGC\_Probe.cs(4,34): error KS001: 'CellBuffer.NoGC.Probe.Count' allocates 'System.Collections.Generic.List<Int32>' with new. Use a struct or native memory, or mark the member [AllowGC].
```

## Names

Repository, packages and CLI use `keensharp`. Keen# source files will use the `.keen` extension. Zero-GC
packages carry `[assembly: NoGC]`, the `.NoGC` package suffix and the `nogc` tag.

## License

MIT
