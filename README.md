# Keen#

**Keen#: memory-efficient code without the memory management.** C# without the garbage. Keen# is C# plus `move`,
`take` and `new(x)`: two keywords, and an allocation that names its allocator. Nothing is implicit except drops. The
compiler checks ownership and lifetimes Rust-style (scopes stand in for lifetime annotations) and writes the
bookkeeping (drops, `try/finally`, struct closures). `new T()` is the GC heap, as in C#; `new(arena) T()` and
`new(pool) T[n]` reuse memory from an arena or a pool over existing .NET pools (`ArrayPool<T>`, ...), so steady-state
code makes no new GC allocations, and `new NativeArena()` instead of `new Arena()` moves it to native memory. There are no
modes or levels: GC allocation is allowed anywhere, as in C#. The output is an ordinary .NET assembly any C# project can
reference as a NuGet package.

The full design is in [docs/design.md](docs/design.md); progress is in [docs/plan.md](docs/plan.md).

## Status: milestone 2, phase 2

Milestone 2 adds the `.ks` front end ([docs/milestone2.md](docs/milestone2.md)). Phases 1 and 2 are in: `move` and
`take`, owned classes and structs with compiler-written drops, owned arrays, explicit allocators (`new(x)`; phase 3 and
after: arenas, pools, `InstancePool<T>`),
consuming methods (`[Consuming]`, with `[return: This]` inferred), the build integration, and the terminal cell buffer written in `.ks`. See [Writing Keen#](#writing-keen)
below and [samples/Keen.Samples](samples/Keen.Samples).

Milestone 1 added no new syntax. It proved the memory-efficiency claim with plain C#, using:

- **[Patina](https://github.com/tomlm/Patina.NET) in strict mode** (`PatinaStrict=true`, Patina.NET 1.2), so
  ownership mistakes are build errors.
- **Explicit allocators** in `KeenSharp.Core` over managed pools (`Pool<T>`/`Lease<T>` over `ArrayPool<T>`, a bump
  `Arena` over pooled chunks), with native ones (`NativePool<T>`, `NativeArena`) in the optional `KeenSharp.Native`.
- **An IL allocation check**, now the optional `KeenSharp.Analyzers.Allocations` (below).
- **One real workload rewritten under those rules:** the XTerm.NET terminal cell buffer. Results are in
  [docs/spike-results.md](docs/spike-results.md).

## Allocation checking (optional)

Proving code allocation-free isn't part of the language. `KeenSharp.Analyzers.Allocations` is optional tooling, like
Rider's Heap Allocation Viewer: it reads the built assembly (Mono.Cecil) and warns about GC-heap allocations in the
members and types you mark `[AllocationFree]` (or the whole assembly, `[assembly: AllocationFree]`; opt a member out
with `[AllocationFree(false)]`). The rules are KS001-KS005: `new` of reference types, boxing, arrays, allocating calls
and string literals. Allocating through an allocator or pool (managed or native) is fine, and so is `throw`. See
[the rules](docs/rules/README.md). Tests assert the same thing at run time with `AllocAssert` from
`KeenSharp.Testing`.

## Writing Keen#

Put `.ks` files in a project that references `KeenSharp.Core` (in this repo, any project with `.ks` files gets the
compiler and strict Patina). The build lowers
each one to C# (`obj/<config>/keen/<name>.ks.cs`) before compiling, so `.ks` and `.cs` files share the project and
each other's types. A `.ks` file is C#, plus:

| Keen# | Meaning |
| --- | --- |
| `class C { ... }` | An owned class: dropped deterministically, never copied implicitly. The compiler writes its `Dispose`, which drops its owned fields in reverse declaration order. |
| owned locals and by-value owned parameters | Dropped at the end of their scope, on every path out, including exceptions. |
| `move x` | Hands ownership of `x` (a local, parameter or field) to a new owner; `x` is empty afterwards and using it is an error. `return x;` moves implicitly. |
| `take this.f` | Moves a value out of a field, leaving it empty. |
| `f = value;` on an owned field | Drops the value `f` held. |
| `new(x) T(...)`, `new(x) T[n]` | Allocates from the allocator `x`: an arena (`Arena`, `NativeArena`) or a pool (`Pool<T>`, `NativePool<T>`, `InstancePool<T>`). Allocators are ordinary owned locals, fields or `ref TArena` parameters. Plain `new` is the GC heap. |
| `Span<T> s = new(pool) T[n];` | A buffer from a pool for the block; the compiler returns it at the end of the block. |

Owned types are classes declared in `.ks` files and types with Patina's `[Owned]` (`Lease<T>`, `Pool<T>`, `Arena`).
Disposables the code creates (`new FileStream(...)`) are owned too; disposable parameters borrow. Borrow with `in` or `ref`: a by-value owned parameter takes ownership.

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

Errors land on `.ks` lines: Keen#'s own (`KEEN001`...), and ownership errors from Patina on the lowered code
(use after `move` is PAT002, an implicit copy `var b = a;` is PAT010). The debugger and stack traces show `.ks`
lines too.

```text
samples\Keen.Samples\Keen\Router.ks(83,17): error PAT002: 'frame' is used after it was moved
```

## Layout

```text
src/
  KeenSharp.Annotations/      [AllocationFree], the marker the optional allocation analyzer checks (netstandard2.0)
  KeenSharp.Core/             Keen#'s core library, the managed default: Pool<T>/Lease<T> over ArrayPool<T>, a bump
                              Arena over pooled byte chunks (and recycled objects of any class),
                              InstancePool<T>, IArena/IBufferPool<T>/IInstancePool<T>, OwnedArray<T>/OwnerArray<T>, DebugGuards
  KeenSharp.Native/           the optional native backing: NativePool<T>/NativeLease<T>,
                              NativeArena, NativeHeap, IAllocator with Allocator.New/Drop, and NativeMemoryManager<T>
                              for Memory<T>-based APIs
  KeenSharp.Analyzers.Allocations/      optional allocation analyzer (Mono.Cecil): KS001-KS005 in [AllocationFree] code
  KeenSharp.Analyzers.Allocations.Cli/  keensharp-allocations, MSBuild-format warnings
  KeenSharp.Compiler/         the Keen# front end: desugar move/take/new(x), bind with Roslyn, lower to C# with #line
  KeenSharp.Compiler.Cli/     keensharp compile, run out of process by the build
  KeenSharp.Build/            KeenSharp.Build.targets: lower .ks files, PatinaStrict, and the allocation analyzer
                              after compile when KeenSharpCheckAllocations is true
  KeenSharp.Testing/          AllocAssert: assert code makes no GC allocations
samples/
  Keen.Samples/               patterns #1 (drop), #5 (take), #6 (consuming builder), design.md's Router/Frame (a pool
                              field and new(_pool) byte[n]) and pooled objects (InstancePool<T>.Shared, Messages),
                              twice: Keen# in Keen/*.ks, idiomatic C# in CSharp/*.cs
spike/
  CellBuffer.Baseline/        trimmed copy of the XTerm.NET buffer, allocation behavior unchanged
  CellBuffer.NoGC/            rewrite: one native slab (the name predates dropping the levels)
  CellBuffer.Pooled/          the baseline's line-per-object shape, lines leased from KeenSharp.Core's Pool<T>
  CellBuffer.NativePooled/    the same shape, lines leased from KeenSharp.Native's NativePool<T>
  CellBuffer.Keen/            CellBuffer.Pooled written in Keen#, with no hand-written Dispose calls
tests/
  KeenSharp.Compiler.Tests/   desugaring, lowering (run, with Patina strict), #line mapping, diagnostics, and an
                              end-to-end dotnet build
  KeenSharp.Analyzers.Allocations.Tests/  every rule, marker and exemption, on code compiled in memory
  KeenSharp.Testing.Tests/
  KeenSharp.Core.Tests/       the managed allocators, their debug guards, and Patina's rules run over code using the
                              managed and the native allocators
  KeenSharp.Native.Tests/     the native allocators, their debug guards and NativeMemoryManager<T>
  CellBuffer.Tests/           behavior tests over all five buffers, a differential fuzzer, zero-allocation tests
benchmarks/
  CellBuffer.Benchmarks/      BenchmarkDotNet: baseline vs NoGC vs Pooled vs NativePooled at 240x67
  CellBuffer.Footprint/       one implementation per process through a mixed workload, JIT or NativeAOT: CSV of
                              throughput, GC counts and process memory (run-footprint.ps1 tabulates repeated runs)
```

## Building

```shell
dotnet build KeenSharp.slnx      # strict Patina everywhere it's on; the spike projects also run the allocation check
dotnet test KeenSharp.slnx
dotnet run --project samples/Keen.Samples
dotnet run -c Release --project benchmarks/CellBuffer.Benchmarks -- --filter "*"
pwsh benchmarks/CellBuffer.Footprint/run-footprint.ps1 -Runs 5 -Seconds 10
```

A project opts in to the allocation check with `<KeenSharpCheckAllocations>true</KeenSharpCheckAllocations>`, which
runs `keensharp-allocations` after every compile over the code marked `[AllocationFree]`. Findings are build warnings
at source locations, and the build prints a summary per assembly:

```text
keensharp-allocations: CellBuffer.NoGC.dll: 91 [AllocationFree] methods checked, 0 warning(s), 0 allocator or pool call(s).
```

## Names

Repository, packages and CLIs use `keensharp` (`keensharp`, `keensharp-allocations`). Keen# source files use the
`.ks` extension. There is no package suffix for allocation-free libraries: a library can say so in its README and
keep the allocation check on in its own build.

## License

MIT
