# Keen#

**Keen#: memory-efficient code without the memory management.** C# without the garbage. Keen# code reads like
ordinary C#, but the compiler checks ownership and lifetimes Rust-style (scopes stand in for lifetime annotations),
writes the bookkeeping (drops, `try/finally`, struct closures), and routes `new` to the allocator in scope. By
default that memory comes from existing .NET pools (`ArrayPool<T>`, `ObjectPool`, ...), so steady-state code makes no
new GC allocations; zero-GC with native memory is an opt-in. The output is an ordinary .NET assembly any C# project can
reference as a NuGet package.

The full design is in [docs/design.md](docs/design.md); progress is in [docs/plan.md](docs/plan.md).

## Status: milestone 2, phase 1

Milestone 2 adds the `.keen` front end ([docs/milestone2.md](docs/milestone2.md)). Phase 1 is in: `move`, `take` and
`gc { }`, owned classes with compiler-written drops, and the build integration. See [Writing Keen#](#writing-keen)
below and [samples/Keen.Samples](samples/Keen.Samples).

Milestone 1 added no new syntax. It proved the memory-efficiency claim with plain C#, using:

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

## Writing Keen#

Put `.keen` files in a project that sets `<KeenSharpVerifyLevel>` and references `KeenSharp.Core`. The build lowers
each one to C# (`obj/<config>/keen/<name>.keen.cs`) before compiling, so `.keen` and `.cs` files share the project and
each other's types. A `.keen` file is C#, plus:

| Keen# | Meaning |
| --- | --- |
| `class C { ... }` | An owned class: dropped deterministically, never copied implicitly. The compiler writes its `Dispose`, which drops its owned fields in reverse declaration order. |
| owned locals and by-value owned parameters | Dropped at the end of their scope, on every path out, including exceptions. |
| `move x` | Hands ownership of `x` (a local, parameter or field) to a new owner; `x` is empty afterwards and using it is an error. `return x;` moves implicitly. |
| `take this.f` | Moves a value out of a field, leaving it empty. |
| `f = value;` on an owned field | Drops the value `f` held. |
| `gc { ... }` | Statements that may allocate on the GC heap; the verifier exempts them. Declarations inside stay visible after the block. |

Owned types are classes declared in `.keen` files and types with Patina's `[Owned]` (`Lease<T>`, `Pool<T>`, `Arena`).
BCL disposables stay plain C#. Borrow with `in` or `ref`: a by-value owned parameter takes ownership.

```csharp
public class Frame
{
    private Lease<byte> _data;                          // owned: returned to its pool when the frame drops
    public Frame(Lease<byte> data) => _data = move data;
    public int Priority => _data.Span[0];
}

var frame = new Frame(pool.New());
if (frame.Priority >= threshold)
    urgent.Enqueue(move frame);                         // the queue owns it now
// frame is dropped here, unless it was moved
```

Errors land on `.keen` lines: Keen#'s own (`KEEN001`...), and ownership errors from Patina on the lowered code
(use after `move` is PAT002, an implicit copy `var b = a;` is PAT010). The debugger and stack traces show `.keen`
lines too.

```text
samples\Keen.Samples\Router.keen(83,17): error PAT002: 'frame' is used after it was moved
```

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
  KeenSharp.Compiler/         the Keen# front end: desugar move/take/gc { }, bind with Roslyn, lower to C# with #line
  KeenSharp.Compiler.Cli/     keensharp compile, run out of process by the build
  KeenSharp.Build/            KeenSharp.Build.targets: lower .keen files, PatinaStrict, run the verifier after compile
  KeenSharp.Testing/          AllocAssert: assert code makes no GC allocations
samples/
  Keen.Samples/               Keen# programs in .keen files: patterns #1 (drop) and #5 (take), a reduced Router/Frame
spike/
  CellBuffer.Baseline/        trimmed copy of the XTerm.NET buffer, allocation behavior unchanged
  CellBuffer.NoGC/            rewrite: one native slab, [assembly: NoGC]
  CellBuffer.Pooled/          the baseline's line-per-object shape, lines leased from KeenSharp.Core's Pool<T>,
                              [assembly: PooledGC]
  CellBuffer.NativePooled/    the same shape, lines leased from KeenSharp.Native's NativePool<T>, [assembly: NoGC]
tests/
  KeenSharp.Compiler.Tests/   desugaring, lowering (run, with Patina strict), #line mapping, diagnostics, and an
                              end-to-end dotnet build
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
dotnet run --project samples/Keen.Samples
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
keensharp-verify: KeenSharp.Core.dll [PooledGC]: 59 methods checked, 0 error(s), 0 warning(s), 6 [AllowGC] site(s).
keensharp-verify: KeenSharp.Native.dll [NoGC]: 76 methods checked, 0 error(s), 0 warning(s), 5 [AllowGC] site(s).
```

## Names

Repository, packages and CLIs use `keensharp` (`keensharp`, `keensharp-verify`). Keen# source files use the `.keen`
extension. Packages at the
default level carry `[assembly: PooledGC]` and need no suffix; zero-GC packages carry `[assembly: NoGC]`, the `.NoGC`
package suffix and the `nogc` tag.

## License

MIT
