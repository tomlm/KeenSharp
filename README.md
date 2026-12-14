# Keen#

**Keen#: memory-efficient code without the memory management.** C# without the garbage. Keen# code reads like
ordinary C#, but the compiler checks ownership and lifetimes Rust-style (scopes stand in for lifetime annotations),
writes the bookkeeping (drops, `try/finally`, struct closures), and routes `new` to the allocator in scope. By
default that memory comes from existing .NET pools (`ArrayPool<T>`, `ObjectPool`, ...), so steady-state code makes no
new GC allocations; zero-GC with native memory is an opt-in. The output is an ordinary .NET assembly any C# project can
reference as a NuGet package.

The full design is in [docs/design.md](docs/design.md); progress is in [docs/plan.md](docs/plan.md).

## Status: milestone 1 spike

The first milestone adds no new syntax. It proves the memory-efficiency claim with plain C#, using:

- **[Patina](https://github.com/tomlm/Patina.NET) in strict mode** (`PatinaStrict=true`, Patina.NET 1.2), so
  ownership mistakes are build errors.
- **Explicit allocators** in `KeenSharp.Core` over managed pools (`Pool<T>`/`Lease<T>` over `ArrayPool<T>`, a bump
  `Arena` over pooled chunks), with native ones (`NativePool<T>`, `NativeArena`) in the optional `KeenSharp.Native`.
- **An IL verifier** (`keensharp-verify`) that checks each assembly against the allocation level it declares. See
  [the rules](docs/rules/README.md).
- **One real workload rewritten under those rules:** the XTerm.NET terminal cell buffer. Results are in
  [docs/spike-results.md](docs/spike-results.md).

## Verification levels

| Level | Attribute | Promise |
| --- | --- | --- |
| Pooled (default target) | `[assembly: PooledGC]` | No new GC allocations in steady state outside `[AllowGC]`; calls into recognized managed pools are allowed |
| Zero-GC (opt-in) | `[assembly: NoGC]` | No GC allocations at all outside `[AllowGC]`; managed pools are rejected too (KS006), so memory comes from native backings |

Both levels run rules KS001-KS005 (`new` of reference types, boxing, arrays, allocating calls, string literals);
`NoGC` adds KS006. An assembly carries one of the two attributes, never both.

## Layout

```text
src/
  KeenSharp.Annotations/      [assembly: PooledGC], [assembly: NoGC] and [AllowGC] (netstandard2.0)
  KeenSharp.Core/             Keen#'s core library, the managed default ([assembly: PooledGC]): Pool<T>/Lease<T> over
                              ArrayPool<T>, a bump Arena over pooled byte chunks, DebugGuards
  KeenSharp.Native/           the optional native backing ([assembly: NoGC]): NativePool<T>/NativeLease<T>,
                              NativeArena, NativeHeap, IAllocator with Allocator.New/Drop, and NativeMemoryManager<T>
                              for Memory<T>-based APIs
  KeenSharp.Verifier/         the IL verifier (Mono.Cecil): levels PooledGC and NoGC, rules KS000-KS006
  KeenSharp.Verifier.Cli/     keensharp-verify, MSBuild-format output
  KeenSharp.Build/            KeenSharp.Build.targets: PatinaStrict + run the verifier after compile
  KeenSharp.Testing/          AllocAssert: assert code makes no GC allocations
spike/
  CellBuffer.Baseline/        trimmed copy of the XTerm.NET buffer, allocation behavior unchanged
  CellBuffer.NoGC/            rewrite: one native slab, [assembly: NoGC]
  CellBuffer.Pooled/          the baseline's line-per-object shape, lines leased from KeenSharp.Core's Pool<T>,
                              [assembly: PooledGC]
  CellBuffer.NativePooled/    the same shape, lines leased from KeenSharp.Native's NativePool<T>, [assembly: NoGC]
tests/
  KeenSharp.Verifier.Tests/   every rule, level and exemption, on code compiled in memory
  KeenSharp.Testing.Tests/
  KeenSharp.Core.Tests/       the managed allocators, their debug guards, and Patina's rules run over code using the
                              managed and the native allocators
  KeenSharp.Native.Tests/     the native allocators, their debug guards and NativeMemoryManager<T>
  CellBuffer.Tests/           behavior tests over all four buffers, a differential fuzzer, zero-allocation tests
benchmarks/
  CellBuffer.Benchmarks/      BenchmarkDotNet: baseline vs NoGC vs Pooled vs NativePooled at 240x67
  CellBuffer.Footprint/       one implementation per process through a mixed workload, JIT or NativeAOT: CSV of
                              throughput, GC counts and process memory (run-footprint.ps1 tabulates repeated runs)
```

## Building

```shell
dotnet build KeenSharp.slnx      # every verified project builds under strict Patina and the verifier
dotnet test KeenSharp.slnx
dotnet run -c Release --project benchmarks/CellBuffer.Benchmarks -- --filter "*"
pwsh benchmarks/CellBuffer.Footprint/run-footprint.ps1 -Runs 5 -Seconds 10
```

A project in this repo opts in with `<KeenSharpVerifyLevel>PooledGC</KeenSharpVerifyLevel>` (or `NoGC`), which
references the annotations and Patina, turns on strict mode, and runs the verifier after every compile. The level
itself is declared in code with `[assembly: PooledGC]` or `[assembly: NoGC]`, so the assembly carries its promise; the
property tells the verifier which level to expect, and the build fails with KS000 if the two disagree. Violations show
up as build errors with source locations. For example, a `new List<int>()` planted in the NoGC spike gives:

```text
spike\CellBuffer.NoGC\_Probe.cs(4,34): error KS001: 'CellBuffer.NoGC.Probe.Count' allocates 'System.Collections.Generic.List<Int32>' with new. Use a struct or native memory (KeenSharp.Native), or mark the member [AllowGC].
```

The build output names each assembly's level:

```text
keensharp-verify: KeenSharp.Core.dll [PooledGC]: 56 methods checked, 0 error(s), 0 warning(s), 6 [AllowGC] site(s).
keensharp-verify: KeenSharp.Native.dll [NoGC]: 76 methods checked, 0 error(s), 0 warning(s), 5 [AllowGC] site(s).
```

## Names

Repository, packages and CLI use `keensharp`. Keen# source files will use the `.keen` extension. Packages at the
default level carry `[assembly: PooledGC]` and need no suffix; zero-GC packages carry `[assembly: NoGC]`, the `.NoGC`
package suffix and the `nogc` tag.

## License

MIT
