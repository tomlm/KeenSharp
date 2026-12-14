# binary-trees

The Computer Language Benchmarks Game's
[binary-trees](https://benchmarksgame-team.pages.debian.net/benchmarksgame/description/binarytrees.html), as a Keen#
sample and a benchmark against C# and Rust.

The program builds a stretch tree of depth `max + 1` and checks it (counts its nodes). It then builds a long-lived
tree of depth `max`. For each depth from 4 to `max`, step 2, it builds `2^(max - depth + 4)` trees, checks each one and
tears it down. Last, it checks the long-lived tree. The benchmark runs at `n = 21`, and the output must match
[the reference](expected/) byte for byte.

**Rules.** Every node must be allocated individually. A program may not implement its own arena, pool or free list,
but it may use a library's memory pool. That is how the fastest Rust entries use `bumpalo` or `typed-arena`, and how C
uses APR pools. KeenSharp.Core and KeenSharp.Native are libraries, so the Keen# variants follow the same rule: the
programs contain no pool logic, and the arenas they use (`Arena`, which recycles objects per class, and
`NativeArena`) are library code in `src/KeenSharp.Core` and `src/KeenSharp.Native`, with their own tests.

## The variants

| Variant | Backing | How nodes are allocated | Parallelism |
| --- | --- | --- | --- |
| [`binarytrees.ks`](binarytrees.ks) | Managed `Arena` (or native, with `new NativeArena()`) | `new(arena) TreeNode(...)`, from an arena per tree; `BottomUpTree<TArena>(ref TArena arena, ...)` takes it as a generic struct parameter | 4 workers, each taking every 4th tree of every depth |
| [`BinaryTrees.Keen`](BinaryTrees.Keen/BinaryTrees.Keen.csproj) | Managed, reused | `binarytrees.ks` compiled by the Keen# compiler: `TreeNode` objects recycled by the `Arena` (`Arena.NewObject<TreeNode>()`) | As the `.ks` |
| [`BinaryTrees.KeenNative`](BinaryTrees.KeenNative/BinaryTrees.KeenNative.csproj) | Native | The same `binarytrees.ks` compiled with `Arena` meaning `NativeArena`: `TreeNode` becomes a struct behind `TreeNode*` | As the `.ks` |
| [`BinaryTrees.CSharpGC`](BinaryTrees.CSharpGC/Program.cs) | GC heap (plain C#) | `new TreeNode(...)` on the GC heap: the published fastest C# program, C# naot #2 | Per depth, 4 `Task.Run` tasks splitting that depth's trees (as published) |
| [`BinaryTrees.PooledGC`](BinaryTrees.PooledGC/Program.cs) | Managed, reused | GC objects recycled by a `KeenSharp.Arena` (`NewObject<TreeNode>()`), one per worker, `Reset()` after every tree | As the `.ks`: 4 long-lived workers, one arena each |
| [`BinaryTrees.NoGC`](BinaryTrees.NoGC/Program.cs) | Native | `TreeNode` lowered to an unmanaged struct handled by `TreeNode*`, allocated from `KeenSharp.Native.NativeArena` (one per worker, `Reset()` after every tree) | As the `.ks` |
| [`rust/`](rust/) | n/a | Rust #5: a `bumpalo::Bump` per tree | rayon over depths and over each depth's trees |

`PooledGC` and `NoGC` are the `.ks` file lowered by hand, the way the compiler should lower it for each backing:
`new Arena()` and `new NativeArena()` where the arenas are created. That is the only difference in the source; there is
no language mode. The hand lowerings pass the concrete arena type (`ref Arena`, `ref NativeArena`). (The project names predate dropping the verification levels.) Their comments name the Keen# construct
each piece comes from.

`Keen` and `KeenNative` are the compiler's output for the same two backings (milestone 2, phase 3; see
[Phase 3 as built](../../docs/milestone2.md#phase-3-as-built)). Both compile `binarytrees.ks` itself. `KeenNative`
makes the one-line switch as a build setting, a `global using Arena = KeenSharp.Native.NativeArena;` in its harness, so
the file stays the same. The lowered code is in `obj/<config>/net10.0/keen/binarytrees.ks.cs`. It has the hand
lowerings' structure: one arena per worker, hoisted out of both loops and reset after every tree, with `BottomUpTree`
taking it as a generic `ref` parameter. With `Arena`, `new TreeNode(l, r)` is `TreeNode.__KeenNew(ref arena, l, r)`, an
object from `Arena.NewObject<TreeNode>()` with the constructor body run on it. With `NativeArena`, `TreeNode` is an
unmanaged struct and the same call takes a zeroed block from `Allocator.New<TreeNode, TAlloc>`. Each harness is a
`Program.cs` that calls the `.ks` file's `Run` through BenchHost.

- **The managed lowering (`PooledGC`).** KeenSharp.Core's managed `Arena` serves values from byte chunks and objects
  from a reusable list per class beside them. `new(arena) TreeNode(l, r)` becomes `arena.NewObject<TreeNode>()`
  followed by the constructor body run on the recycled object (`Init(l, r)`, which assigns every field). After the
  first tree of the largest size, every tree reuses the same objects, so the steady state makes no GC allocations.
- **The native lowering (`NoGC`)** follows design.md's "owned class with a native allocator in scope → struct handle
  over native memory". `new TreeNode(l, r)` becomes `Allocator.New<TreeNode, NativeArena>(ref arena)` plus the constructor
  body. `NativeArena` chunks never move, so the pointers stay valid until `Reset()`. Nothing touches the GC heap
  outside setup and output.
- **Arena hoisting.** The `.ks` declares `var arena = new Arena();` inside the per-tree loop body, as Rust #5 makes a `Bump`
  per tree. Both lowerings hoist it to one arena per worker and turn the end of the block into `Reset()`: same
  semantics (every node is freed at the closing brace), no arena setup per tree.
- **Threads.** KeenSharp arenas are single-threaded, so no arena is shared across threads. The published C# program
  has one arena-free task per quarter of each depth. Rust #5 makes an arena per tree inside rayon tasks. The Keen#
  variants run one long-lived worker per thread, each owning its arena. Workers split every depth the way the C#
  program's tasks do, but they don't wait for each other between depths. Thread setup and output happen once, as
  ordinary C# that allocates. The tree code in `Worker`, `StretchCheck` and `TreeNode` makes no GC allocations after
  warm-up; the tests measure that, and the projects opt in to the optional allocation analyzer to check it.
- **Project settings.** Every C# variant uses the published C# program's settings
  ([BinaryTrees.props](BinaryTrees.props)): server GC, concurrent GC, NativeAOT with `OptimizationPreference=Speed` and
  `IlcInstructionSet=native`. The variants differ only in how they allocate. The Rust build uses the game's flags
  (`opt-level=3`, `codegen-units=1`) and `target-cpu=native`.

Changes to the published programs: CSharpGC takes its task count from `--workers` (default 4, the published value) and
writes `\n` line endings on Windows too. It also splits each depth's trees so the counts are right for any task count,
and moves Main's body into `Run` for the tests. Rust #5 is unchanged.

Common command line for the C# variants: `BinaryTrees.<Variant> [n] [--workers N] [--stats]`. `n` defaults to 10.
`--workers 0` means one per logical processor. `--stats` prints a `binarytrees-stats` line to stderr with GC counts,
allocated bytes, GC pause time and peak working set.

## Running it

```powershell
./run-binarytrees.ps1                                  # n = 21, 3 runs each: JIT, NativeAOT (win-x64), Rust
./run-binarytrees.ps1 -Depth 16 -Runs 1 -Modes jit     # quick smoke test
./run-binarytrees.ps1 -Workers 0 -WorkstationGC -OutCsv bt.csv
```

The script builds the C# variants for the JIT and publishes them as NativeAOT. It puts `vswhere.exe` on PATH for the
native linker, and the projects take the patched ILCompiler on older 10.0 SDKs, as `CellBuffer.Footprint` does. It
builds `rust/` with cargo from PATH or `%USERPROFILE%\.cargo\bin`, and skips Rust with a message if there is no cargo.
Each variant runs in its own process, `-Runs` times per mode. The script prints medians of wall time, user + kernel
CPU time, peak working set (measured from outside, so Rust is included), GC collections per generation, allocated
bytes and GC pause time. It fails if any run's output differs from the expected output.

`-Workers` (default 4) sets the C# variants' `--workers` and Rust's `RAYON_NUM_THREADS`. Use `-WorkstationGC` to
run .NET with `DOTNET_gcServer=0`.

Tests: `tests/BinaryTrees.Tests` runs every C# variant, the compiled ones included, at n = 10 with 1, 3, 4 and 8
workers against [expected/n10.txt](expected/n10.txt), the Benchmarks Game's own output file. It also runs n = 14 and
n < 6 against the closed form (a depth-d tree has 2^(d+1) − 1 nodes), and checks that
[expected/n21.txt](expected/n21.txt) matches the closed form. Further tests check that the native workers (`NoGC`,
`KeenNative`) allocate nothing and the managed ones (`PooledGC`, `Keen`) allocate only while their arena grows.

## What the compiler needed to compile `binarytrees.ks`

These were phase 3 of [milestone 2](../../docs/milestone2.md), and all but the last are done
([Phase 3 as built](../../docs/milestone2.md#phase-3-as-built) has the details):

1. **Owned classes allocated from an arena.** Done. `new(arena) TreeNode(...)` comes from the arena: one `Arena` serves every class through `Arena.NewObject<T>()`, a reusable object list per class
   beside its byte chunks. With a `NativeArena` the class becomes a struct over native memory (item 8).
2. **Constructors run on allocator memory.** Done. `new C(args)` lowers to `C.__KeenNew(ref arena, args)`: take an
   object (or a zeroed native block), then run the constructor body on it (`__KeenInit`). On a reused object the
   fields the constructor doesn't set first are reset to their initializers or defaults.
3. **Owned self-referential fields.** Done. `TreeNode? left, right` are legal. A tree needs no drop, recursive or not:
   see item 4.
4. **Drop elision for arena values.** Done, per type: an owned class created with an arena in scope whose drop does
   nothing (it owns only other such classes) is an *arena class*, with no `IDisposable`, no `try/finally` and no drop
   anywhere. A class whose drop does something still comes from the heap in an arena scope, since an arena never runs
   drops.
5. **Recursion that returns owned values.** Done. Arena classes aren't owned (the arena frees them), so the
   temporaries flow into the constructor with nothing to move. Arena objects are shared freely within their arena, so
   there is no use-after-move check for them; their rule is the region (below).
6. **An allocator that flows into callees.** Done. First as `uses allocator` (a hidden generic parameter), now an
   explicit one: `BottomUpTree<TArena>(ref TArena arena, int depth) where TArena : struct, IArena`, and each call passes
   `ref arena`. The result belongs to the caller's arena (`[return: RegionOf(nameof(arena))]`).
7. **Arena hoisting.** Done. An arena declared by the first statement of a loop body, and only allocated from, called
   on and passed by `ref` there, becomes one arena before the outermost loop it can leave, reset in a `finally` at the
   end of every iteration.
8. **The native class-to-struct lowering.** Done. `class TreeNode` becomes `unsafe struct TreeNode`, references become
   `TreeNode*`, `left.ItemCheck()` becomes `left->ItemCheck()`, `left is null` becomes `left == null`.
9. **Borrows across threads.** Still open. The `.ks` file now runs its workers under `Parallel.For`, whose lambdas
   can't outlive the call (Patina's built-in manifest marks its body `borrowed`, so they may capture arena objects
   too). With `Task.Run` and `Task.WaitAll`, Patina reports the lambdas' borrow of the owned `checks` array (PAT021),
   because it can't see that `WaitAll` joins them; recognizing that is a planned Patina addition (structured
   concurrency). v1 still has no `Send`/`Sync` (a design non-goal).

No node can outlive its arena (design.md's "Arena objects and their regions"): Patina 1.4's PAT032 reports a node
stored somewhere longer-lived, returned past its block, or captured by a task, and Debug builds check every access
through a node against its arena's generation. `binarytrees.ks` compiles clean under both, unchanged; see
[Arena regions](../../docs/milestone2.md#arena-regions-after-phase-3). Release builds carry no check, and the timings
below didn't change.

### Timing with hyperfine

`run-hyperfine.ps1` (PowerShell 7) is for the published numbers: it publishes the C# variants as NativeAOT, builds the
Rust programs, checks every program's output, and times them with [hyperfine](https://github.com/sharkdp/hyperfine)
(10 runs and 2 warm-ups by default, each in its own process). It compares like with like in two groups:

| Group | Rust | C# and Keen# lowerings |
| --- | --- | --- |
| `parallel` | Rust #5: bumpalo + rayon, `RAYON_NUM_THREADS` = `-Threads` | `--workers` = `-Threads` (default 4) |
| `single` | `box_single` (a `Box` per node, freed node by node) and `bump_single` (one bumpalo arena, `reset()` per tree) | `--workers 1` |

```powershell
./run-hyperfine.ps1                       # depth 21, 10 runs, 2 warm-ups, 4 threads; results in results/
./run-hyperfine.ps1 -WorkstationGC        # .NET with DOTNET_gcServer=0
```

Run it on a quiet machine: at a few hundred milliseconds per run, another busy process can swing the results by 30%.

## Results (depth 21)

hyperfine 2.0.0, 10 runs and 2 warm-ups per command, each in its own process; NativeAOT (win-x64) for the .NET
programs, `--release` with `target-cpu=native` for Rust; server GC for .NET (as the published C# program uses). 13th
Gen Intel Core i7-1360P laptop, Windows 11, Dec 14, 2026 (`./run-hyperfine.ps1`). Every program's output was checked
against `expected/n21.txt` first. "Hand-written" is the `.ks` file lowered by hand (`PooledGC`, `NoGC`); "compiled" is
what the Keen# compiler makes of the same file (`Keen`, `KeenNative`).

**Parallel, 4 threads**

| Program | Mean | vs Rust, same structure |
| --- | ---: | ---: |
| Rust #5: bumpalo + rayon, a fresh arena per tree | 2.31 s ± 0.05 | 1.52× slower |
| Rust: 4 workers, one arena each, reset per tree (`bump_workers`) | **1.52 s ± 0.03** | 1.00 |
| C# on the GC (the published C# program) | 6.64 s ± 0.20 | 4.4× slower |
| Keen# managed, hand-written (`PooledGC`) | 4.21 s ± 0.26 | 2.8× slower |
| Keen# managed, compiled (`Keen`, `using new Arena()`) | 4.37 s ± 0.22 | 2.9× slower |
| Keen# native, hand-written (`NoGC`) | 1.78 s ± 0.04 | 1.17× slower |
| Keen# native, compiled (`KeenNative`, `using new NativeArena()`) | 1.96 s ± 0.04 | 1.29× slower |

**Single-threaded**

| Program | Mean | vs Rust, same structure |
| --- | ---: | ---: |
| Rust: a `Box` per node (`box_single`) | 31.5 s ± 0.6 | (see below) |
| Rust: one arena, reset per tree (`bump_single`) | **3.62 s ± 0.06** | 1.00 |
| C# on the GC | 11.3 s ± 0.6 | 3.1× slower |
| Keen# managed, hand-written | 6.92 s ± 0.23 | 1.9× slower |
| Keen# managed, compiled | 6.72 s ± 0.26 | 1.9× slower |
| Keen# native, hand-written | 4.49 s ± 0.18 | 1.24× slower |
| Keen# native, compiled | 5.11 s ± 0.07 | 1.41× slower |

Reading them:

- **The compiler's managed output matches the hand-written lowering:** 4% slower on 4 threads and 3% faster on one,
  both within the runs' spread. It allocates nodes through `Arena.NewObject<TreeNode>()` (a per-class object list in
  the arena) where `PooledGC` uses an `ObjectArena<TreeNode>` directly. The extra slot lookup doesn't show.
- **The compiler's native output is 10–14% behind `NoGC`.** The lowered code has `NoGC`'s structure (one hoisted
  arena per worker, a reset per tree, `Allocator.New` plus the constructor body per node), so we bisected the
  difference by changing `NoGC` toward the compiled code, at depth 21 with one worker. Making `ItemCheck` an instance
  method called through `left->ItemCheck()` costs nothing (−1%). Writing `BottomUpTree` and `New` generic over the
  allocator (`BottomUpTree<TAlloc>(ref TAlloc alloc)`, `Allocator.New<TreeNode, TAlloc>`), as `uses allocator` lowers
  them, costs 11–16%. The same code with a concrete `ref NativeArena` is back within noise of `NoGC`. So the gap is
  the generic hidden allocator parameter: NativeAOT compiles the generic instantiation of the hot recursive path less
  well than the concrete method, even though `TAlloc` is a struct and the code is specialized. The managed backing
  doesn't show the effect. A fix in the compiler would pass the concrete allocator type when every caller of a
  `uses allocator` method gives it the same one (here, always `NativeArena`), keeping the generic form for mixed
  callers. Not done yet.
- **Compare like with like.** Against Rust with the same structure (one arena per worker, reset per tree), the
  hand-written native lowering is 17% slower on 4 threads and 24% slower on one, and the compiled one 29% and 41%. Rust
  #5's fresh bumpalo arena per tree costs it 52% against its own per-worker version.
- **Arenas are the whole game.** Per-node allocation is slow everywhere: the GC version is 3–4× behind Rust's arena
  versions, and Rust's `Box` per node takes 31 s. That number is mostly the Windows heap (`HeapAlloc`) under millions
  of small allocations and frees; on Linux with glibc it would be several times faster, so don't read it as "Rust is
  slow".
- **The managed arena is the GC-friendly middle:** 1.5–1.7× faster than the GC version by reusing node objects, but
  the nodes are still GC objects that the collector traces, so it stays well behind native memory.
- **What's left between the native lowering and Rust:** the per-node path is a capacity check, a pointer bump and
  zeroing 16 bytes, close to bumpalo's. The remaining gap is plausibly code generation (NativeAOT's RyuJIT versus
  LLVM on a recursive hot loop), the zeroing (bumpalo writes the node directly), and the disposed-arena check per node.
- This machine varies from run to run: an earlier run (before the compiled variants existed) had `bump_single` at
  3.09 s and `box_single` at 49 s. Compare within one table.

### Explicit allocators

The results above were measured with `using new` and `uses allocator`. `binarytrees.ks` now uses explicit allocators
(`new(arena) TreeNode(...)`, `BottomUpTree<TArena>(ref TArena arena, ...)`), and the native nodes come from
`IArena.New<TreeNode>()` rather than `IAllocator.Allocate(size, alignment)`; the table hasn't been remeasured since.

## Rust

See [rust/README.md](rust/README.md). Besides Rust #5 (`src/main.rs`), the Cargo project builds two single-threaded
comparison programs in `src/bin`: `box_single` and `bump_single`. They aren't Benchmarks Game entries.
