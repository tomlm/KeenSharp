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
programs contain no pool logic, and the one allocator added for them (`ObjectArena<T>`) is library code in
`src/KeenSharp.Core`, with its own tests.

## The variants

| Variant | Level | How nodes are allocated | Parallelism |
| --- | --- | --- | --- |
| [`binarytrees.keen`](binarytrees.keen) | `PooledGC` (or `NoGC` with `NativeArena`) | Plain `new TreeNode(...)`, served by a block-scoped `using new Arena()` per tree | 4 workers, each taking every 4th tree of every depth |
| [`BinaryTrees.CSharpGC`](BinaryTrees.CSharpGC/Program.cs) | none (plain C#) | `new TreeNode(...)` on the GC heap: the published fastest C# program, C# naot #2 | Per depth, 4 `Task.Run` tasks splitting that depth's trees (as published) |
| [`BinaryTrees.PooledGC`](BinaryTrees.PooledGC/Program.cs) | `PooledGC`, verified | GC objects recycled by `KeenSharp.ObjectArena<TreeNode>`, one per worker, `Reset()` after every tree | As the `.keen`: 4 long-lived workers, one arena each |
| [`BinaryTrees.NoGC`](BinaryTrees.NoGC/Program.cs) | `NoGC`, verified | `TreeNode` lowered to an unmanaged struct handled by `TreeNode*`, allocated from `KeenSharp.Native.NativeArena` (one per worker, `Reset()` after every tree) | As the `.keen` |
| [`rust/`](rust/) | n/a | Rust #5: a `bumpalo::Bump` per tree | rayon over depths and over each depth's trees |

`PooledGC` and `NoGC` are the `.keen` file lowered by hand, the way the compiler should lower it at each level. Their
comments name the Keen# construct each piece comes from.

- **The `PooledGC` lowering.** KeenSharp.Core's managed `Arena` serves only `unmanaged` values, so an arena serving an
  owned class gets a typed object arena for it, `ObjectArena<TreeNode>`. `new TreeNode(l, r)` becomes `arena.New()`
  followed by the constructor body run on the recycled object (`Init(l, r)`, which assigns every field). After the
  first tree of the largest size, every tree reuses the same objects, so the steady state makes no GC allocations.
- **The `NoGC` lowering** follows design.md's "owned class with a native allocator in scope → struct handle over
  native memory". `new TreeNode(l, r)` becomes `Allocator.New<TreeNode, NativeArena>(ref arena)` plus the constructor
  body. `NativeArena` chunks never move, so the pointers stay valid until `Reset()`. Nothing touches the GC heap
  outside setup and output.
- **Arena hoisting.** The `.keen` puts `using new Arena()` inside the per-tree loop body, as Rust #5 makes a `Bump`
  per tree. Both lowerings hoist it to one arena per worker and turn the end of the block into `Reset()`: same
  semantics (every node is freed at the closing brace), no arena setup per tree.
- **Threads.** KeenSharp arenas are single-threaded, so no arena is shared across threads. The published C# program
  has one arena-free task per quarter of each depth. Rust #5 makes an arena per tree inside rayon tasks. The Keen#
  variants run one long-lived worker per thread, each owning its arena. Workers split every depth the way the C#
  program's tasks do, but they don't wait for each other between depths. Thread setup and output happen once, in
  `[AllowGC]` code (the `.keen`'s `gc { }` block). The tree code in `Worker`, `StretchCheck` and `TreeNode` is what
  the verifier checks.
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

Tests: `tests/BinaryTrees.Tests` runs every C# variant at n = 10 with 1, 3, 4 and 8 workers against
[expected/n10.txt](expected/n10.txt), the Benchmarks Game's own output file. It also runs n = 14 and n < 6 against the
closed form (a depth-d tree has 2^(d+1) − 1 nodes), and checks that [expected/n21.txt](expected/n21.txt) matches the
closed form. A further test checks that the NoGC worker allocates nothing.

## What the compiler needs to compile `binarytrees.keen`

None of these are in [milestone 2](../../docs/milestone2.md), which leaves out owned classes allocated from a pool or
arena and native-backed owned classes.

1. **Owned classes allocated from a scope allocator.** `new TreeNode(...)` with `using new Arena()` in scope must
   resolve to the arena. The managed `Arena` serves only `unmanaged` values, so an arena serving a class needs a typed
   object arena per class (`ObjectArena<T>`). At `NoGC` the class becomes a struct over native memory.
2. **Constructors run on allocator memory.** `new C(args)` lowers to "take an object or block, then run the
   constructor body on it". On recycled objects, that body must assign every field, including fields the source
   constructor leaves at their defaults.
3. **Owned self-referential fields.** `TreeNode? left, right` are owned, nullable and recursive. A node owns its
   subtree, and `null` means no child. A heap-allocated tree would need a recursive drop (and a non-recursive one,
   for deep trees). An arena-allocated tree needs none.
4. **Drop elision for arena values.** Dropping a value from an arena does nothing: no `IDisposable`, no `try/finally`
   per node. The arena frees everything at the end of its block.
5. **Recursion that returns owned values.** `BottomUpTree` returns a new owned tree. Its temporaries move into the
   constructor's by-value parameters without `move`. Ownership checking has to follow this through recursion.
6. **An allocator that flows into callees.** `BottomUpTree` uses plain `new` but declares no allocator. Its nodes must
   come from its caller's arena. This is design.md's open question "should a method be able to opt in to its
   caller's allocator (`uses allocator`)?". The `.keen` uses that candidate syntax. Both lowerings pass the arena as a
   hidden `ref` parameter. The alternative available today is an explicit `Arena` parameter with `new(arena)`.
7. **Arena hoisting.** A block-scoped arena inside a loop lowers to one arena outside the loop, reset at each block
   exit. Otherwise every iteration would set up and tear down an arena, which costs GC allocations at `PooledGC`.
8. **The `NoGC` class-to-struct lowering.** Member access on a handle (`left.ItemCheck()` → `TreeNode.ItemCheck(p)`),
   `null` as a null handle, and `is null` checks.
9. **`gc { }` around thread setup.** The `gc { }` block is in milestone 2. Lending `checks` slices to tasks is a
   borrow that crosses threads, which v1 doesn't check (no `Send`/`Sync`, a design non-goal).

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

## Rust

See [rust/README.md](rust/README.md). Besides Rust #5 (`src/main.rs`), the Cargo project builds two single-threaded
comparison programs in `src/bin`: `box_single` and `bump_single`. They aren't Benchmarks Game entries.
