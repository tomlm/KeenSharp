# Milestone 1 spike results

> Since Dec 14, 2026, allocation checking is no longer part of the language ([plan.md](plan.md), decision 7). The
> verification levels this spike used (`[assembly: PooledGC]`, `[assembly: NoGC]`, `[AllowGC]`) are gone, and the IL
> verifier is now the optional `KeenSharp.Analyzers.Allocations`. The results below are unchanged; `CellBuffer.NoGC`
> is a project name, not a level.

**The claim:** plain C#, written under strict Patina ownership rules and checked by the IL allocation verifier, can run a real
workload with flat steady-state allocations and equal or better throughput: on managed pools by default, and with zero
GC allocations on native backings as an opt-in.

**The workload:** the XTerm.NET terminal cell buffer, in four versions:

| Version | Shape | Backing |
| --- | --- | --- |
| `CellBuffer.Baseline` | Trimmed copy, allocation behavior unchanged: lines are GC objects in a ring | GC |
| `CellBuffer.Pooled` | The baseline's shape; every line is a `Lease<BufferCell>` from a `KeenSharp.Core` `Pool<BufferCell>` | Managed (`ArrayPool`) |
| `CellBuffer.NativePooled` | The same shape; every line is a `NativeLease<BufferCell>` from a `KeenSharp.Native` `NativePool<BufferCell>` | Native |
| `CellBuffer.NoGC` | Every line in one native block; a line is a slot number | Native |

`Pooled` and `NativePooled` are what Keen#'s `class Line` lowers to with a managed or a native pool in scope.

## Result: milestone 1 exit criteria met

| Exit criterion | Status |
| --- | --- |
| Builds under strict Patina and the allocation verifier | Met. Every assembly checked, 0 violations: `CellBuffer.Pooled` (90 methods), `KeenSharp.Core` (56), `CellBuffer.NoGC` (91), `CellBuffer.NativePooled` (89) and `KeenSharp.Native` (76); the native ones were also checked to make no calls into managed pools. The only exempted members were panic messages, the debug-guard switch read, and the `NativeMemoryManager<T>` factories. |
| Flat steady-state allocations | Met. The native rewrites allocate nothing on the GC heap in any benchmark or footprint run. The managed `Pooled` allocates nothing once its pool is warm. Its arrays are rented the first time scrollback grows, so the scroll-while-filling benchmark and process start-up show allocations, and the 10-second footprint runs show 0 bytes in the measured workload. |
| Same behavior as the baseline | Met: shared behavior tests against all four, plus a differential fuzzer that compares full state after every step (40 seeds × 500 operations per rewrite). For both pooled variants it also checks that leases out always equal lines held. |
| Equal or better throughput | Met. Every rewrite is equal or faster in every scenario except scroll-while-filling, which is too noisy to call. The managed pool is the slowest rewrite on region scrolls and scroll-down, and still not slower than the baseline. |
| A list of the friction only a compiler fixes | Met: below. |

## Benchmarks

BenchmarkDotNet 0.15.8, .NET 10.0.16 (JIT), 13th Gen Intel Core i7-1360P (laptop), Windows 11. The grid is 240×67
with 1,000 lines of scrollback, matching XTerm.NET's `ParseBenchmarks`. All 28 rows come from one run of the final
code; ratios are against the baseline in the same run. This laptop varies by 20–30% between runs (the baseline's
print time has ranged from 28 to 44 µs across runs), so compare ratios, not absolute times. Run it yourself with
`dotnet run -c Release --project benchmarks/CellBuffer.Benchmarks -- --filter "*"`.

| Scenario | Baseline | Pooled (managed) | NativePooled | NoGC | Baseline allocated |
| --- | ---: | ---: | ---: | ---: | ---: |
| Print a full screen (wraps and scrolls every row, at capacity) | 36.12 µs | 31.87 µs (0.88) | 35.55 µs (0.98) | 36.41 µs (1.01) | 0 |
| Full-screen scroll at capacity (the baseline's recycling path) | 382.2 ns | 276.6 ns (0.73) | 356.2 ns (0.93) | 363.5 ns (0.95) | 0 |
| Region scroll (DECSTBM rows 1-65, the tmux shape) | 1,267.0 ns | 1,119.1 ns (0.91) | 440.3 ns (0.36) | 404.3 ns (0.33) | 4,896 B per line |
| Scroll down (RI, CSI T) | 1,942.8 ns | 1,122.0 ns (0.61) | 580.8 ns (0.32) | 357.6 ns (0.19) | 4,896 B per line |
| Erase screen (ED 2) | 17.61 µs | 16.41 µs (0.93) | 15.78 µs (0.90) | 16.02 µs (0.91) | 0 |
| Resize 240×67 to 200×50 and back, full scrollback | 2,114.2 µs | 101.9 µs (0.05) | 79.2 µs (0.04) | 565.2 µs (0.28) | 8,873,832 B |
| Full-screen scroll while scrollback fills (per line, median) | 3.04 µs | 2.58 µs | 3.87 µs | 3.22 µs | 4,864 B per line |

GC allocations by the rewrites: none in any row, except `Pooled` in the scroll-while-filling row (5,144 B per line),
where every line is the first rent of its array from a cold pool.

### Reading the numbers

- **Printing, scrolling at capacity and erasing:** every rewrite matches or beats the baseline, which had already been
  through a zero-allocation pass for these paths. The managed `Pooled` is the fastest of the four here, plausibly
  because a managed `Span` over an array lets the JIT keep bounds-check elimination and vectorized fills.
- **Region scroll and scroll-down:** where the baseline allocates a new line object (about 4.8 KB) per line.
  - NoGC rotates slot numbers: 3–5× faster.
  - NativePooled returns the dropped line's lease and takes a new one, a native free-list pop and push: about 3× faster.
  - The managed `Pooled` does the same through its own `ArrayPool` instance, whose rent and return take a lock: it is
    1.1–1.7× faster than the baseline, but 1.9–2.5× slower than the native pool. This is the one place the design's
    "the throughput difference is small" doesn't hold. A managed pool that keeps its own single-threaded free list
    of arrays, instead of going through `ArrayPool`, would likely close most of the gap; that is a design choice
    (it means not building on `ArrayPool` for this pool), noted in the plan.
- **Resize:** the baseline allocates a new array per line. NoGC rearranges rows inside its block. Both pooled variants
  copy no cells: slots may be longer than lines, so only the small line entries move. That makes them 20–27× faster.
- **Scroll while scrollback fills is inconclusive.** Each iteration starts from an empty buffer, so the benchmark
  runs only 20 single-shot iterations, and the standard deviation is as large as the mean. It is also the only
  scenario where the managed pool is cold.
- **The baseline's allocations are gen0 and gen1 garbage.** At 240 columns every new line is about 4.8 KB, and a
  resize produces about 8.9 MB.

## Footprint: JIT and NativeAOT

`benchmarks/CellBuffer.Footprint` runs a mixed workload (full-screen prints, region scrolls, scroll-downs, erases and
periodic 240×67 ↔ 200×50 resizes) at 240×67 with **10,000** lines of scrollback, in its own process per run, for 10
seconds. Medians of 3 runs per row; same machine, idle. Run it with `benchmarks/CellBuffer.Footprint/run-footprint.ps1`.

| Mode | Version | Throughput (steps/s) | GC allocated in workload | GC collections (gen0/1/2) | Peak working set | Private bytes |
| --- | --- | ---: | ---: | --- | ---: | ---: |
| JIT | Baseline | 1,572 | 11.2 GB | 1,616 / 1,615 / 431 | 170.6 MB | 114.2 MB |
| JIT | Pooled (managed) | 25,513 | 0 | 6 / 5 / 1 (start-up) | 76.9 MB | 66.2 MB |
| JIT | NativePooled | 30,967 | 0 | 0 | 68.8 MB | 9.5 MB |
| JIT | NoGC | 7,560 | 0 | 0 | 67.5 MB | 8.9 MB |
| NativeAOT | Baseline | 1,760 | 12.5 GB | 1,820 / 1,819 / 478 | 157.8 MB | 90.8 MB |
| NativeAOT | Pooled (managed) | 28,584 | 0 | 6 / 5 / 1 (start-up) | 61.2 MB | 60.6 MB |
| NativeAOT | NativePooled | 35,843 | 0 | 0 | 54.2 MB | 4.5 MB |
| NativeAOT | NoGC | 10,272 | 0 | 0 | 53.9 MB | 4.4 MB |

- **Memory:** the cell data alone is about 48 MB (10,067 lines × 240 cells × 20 bytes). Every rewrite's peak working
  set is close to that plus a small runtime: 54 MB for the native versions under NativeAOT, 61 MB for the managed pool.
  The baseline needs 158–171 MB, because the GC keeps headroom on top of the live data.
- **GC:** the baseline collects thousands of times in 10 seconds, including over 400 gen2 collections. The native
  versions never collect. The managed pool collects a handful of times at start-up, while its arrays are first rented,
  and never again: its ~51 MB of arrays live in gen2 for good. That is the "lives in gen 2; counted in heap size" row of
  the design's backing comparison, measured.
- **Throughput:** in this resize-heavy mix both pooled versions are 16–20× faster than the baseline, which allocates a
  new array per line on every resize against 10,000 lines. The managed pool runs at 80–82% of the native pool's speed,
  mostly the `ArrayPool` lock on region scrolls noted above. NoGC is slower than the pooled versions here because its
  resize copies every row.
- **NativeAOT** is faster than the JIT for every version (12–36%), and removes about 14 MB of JIT and code memory
  from the working set. "Private bytes" for the native versions is low because their cell memory comes from the C
  runtime heap, which the counter reports differently from the GC heap; peak working set is the comparable number.
- This answers "does it use memory like a native program?" for this workload: under NativeAOT with native backings,
  memory tracks live data within a few MB and the GC never runs. The .NET runtime is still in the process.

## Friction only a compiler fixes

This is the milestone's exit list: what writing these four versions in plain C# took, that Keen#'s compiler removes.
It came up while writing `CellBuffer.NoGC`, `CellBuffer.NativePooled`, `CellBuffer.Pooled` and the allocators in
`KeenSharp.Core` and `KeenSharp.Native`.

| Friction in C# | What KeenSharp does instead |
| --- | --- |
| **Copying an owned struct.** Nothing in C# stops `var copy = grid;`, which aliases the native memory, and then both copies free it. Patina flags it (PAT010), but only in projects that run Patina; the tests and benchmarks don't. | `class` is move-only; copying is a compile error everywhere. |
| **`using` versus passing by `ref`.** A `using var` local is read-only, so an owned struct that must be passed by `ref` (to `AllocAssert.Zero`, for example) can't use `using`. Every test needed `try/finally` around `Dispose`. | Drops are compiler-inserted, and borrows don't conflict with scope-end drops. |
| **Dispose on every path.** An early `return` in `Dispose` left two blocks unfreed on one path (PAT006). Fixed by freeing unconditionally. | Drop is generated, with drop flags. |
| **`[Owns]` on raw pointers.** Each `NativeMemory` field needed the attribute before Patina accepted storing an allocation in it (PAT005). | Fields of owned types own their values by type. |
| **`unsafe` boilerplate.** Pointer arithmetic, `fixed`, row-address helpers, and manually dropping bounds checks in the hot loop to match the baseline's speed. | Owned classes lower to struct handles over native memory; the safe surface is the default. |
| **Delegates.** The baseline's `Func<AttributeData>` provider had to become a plain field. Every lambda in a hot path has to be hand-rolled. | Lambdas lower to struct closures. |
| **Exceptions and strings.** Argument checks go through throw helpers so string literals only appear on throw paths (KS005). | `Result<T, E>`; panics for the rest; UTF-8 strings. |
| **Borrowed views.** `GetLine` returns a `Span<BufferCell>` into native memory. Nothing stops a caller keeping it across a `Resize`, which frees that memory. | The no-stored-borrows rule: a borrow cannot outlive the call that produced it. |
| **Test plumbing.** Measuring allocations on owned state needed a custom `RefAction<T>` delegate type, because lambdas can't capture `ref` locals. | Struct closures over borrows. |
| **Ownership behind pointers is invisible.** `CellBuffer.NativePooled` stores each line's lease in a native array of line structs. Patina can't follow ownership through a raw pointer, so a planted leak (a region scroll that never returned its lease) built cleanly; only the tests' lease-count invariant caught it. | Owned fields and collections of owned values are part of the type system, so the compiler drops and checks them. |
| **Pointer idioms fight the analyzer.** `Own.Take` is generic and can't take a pointer, and Patina counts a pointer cast (`(byte*)state`) as a move. The allocators had to free through their fields directly and compute offsets inline. | Owned classes are written as classes; the pointers only exist in the lowered C#. |
| **Struct constructors.** `new Arena()` silently skipped a constructor whose parameters were all optional and produced an arena with no memory, caught only by a test. | Owned `class` construction always runs a constructor. |
| **Fixed-size slots.** A pool's slot length is fixed, so a terminal resize to a new width needed a design choice. The first version took every line from a new pool on a width change, and was 2× slower than the baseline. The fix makes slots longer than lines and keeps the pool. | `new Line()` from a scope's allocator; how slots are sized is the allocator's business. |
| **Array elements hide ownership too.** The managed `CellBuffer.Pooled` keeps its line entries (each holding a lease) in a rented array. Patina doesn't track owners inside array elements, so storing a lease there needed `Own.Escape`, and the lease-count invariant in the tests is again the only check. | Collections of owned values are owned types: the compiler drops their elements and checks moves in and out. |
| **Warm-up differs by backing.** A managed pool rents each array the first time it is needed, so growing scrollback allocates until the pool is warm, where the native slab exists up front. Zero-allocation tests had to say "after warm-up" explicitly. | Scope-routed `new` picks the backing; pre-warming a pool is one option on the allocator, not a code change. |
| **The backing is not a one-line change in C#.** `Pooled` and `NativePooled` share their logic, but about 80 of their ~580 lines differ: pointer versus `ref` syntax, the pool and lease types, and where the line entries live (a managed lease holds an array reference, so it can't sit in native memory). | Swapping `new Pool<T>(...)` for `new NativePool<T>(...)` where the pool is created is the whole change; the lowering adapts. |

## What it took

`CellBuffer.NoGC.TerminalGrid` is an `[Owned]` struct over three native blocks:

- **Cells:** capacity × stride `BufferCell`s in one `NativeMemory` block.
- **Line info:** a block holding the wrap flag, wide-cell flag and version per slot.
- **Ring:** maps a logical line to its slot.

The rewrite changed how memory is held and touched, not what the buffer does:

| Baseline | NoGC |
| --- | --- |
| `CircularList<BufferLine>` of class lines, each with a `BufferCell[]` | One slab of cells; a line is a slot number |
| Region scroll: `Splice` removes a line object and inserts a new one (plus a `params` array) | Rotate slot numbers within the region and clear one slot |
| Resize: a new array per line, and a new ring array | Relayout inside the existing block when it fits; one native allocation when it grows |
| `Func<AttributeData>` erase-attribute provider | A plain `AttributeData` field |
| `TranslateToString` returns a `string` | `WriteText` writes into a caller's `Span<char>` |

`CellBuffer.NativePooled.NativePooledTerminal` keeps the baseline's structure: a ring of line entries, each holding
its cells as a `NativeLease<BufferCell>` from one `NativePool<BufferCell>`, plus its flags. `CellBuffer.Pooled`'s
`PooledTerminal` is the same code over `KeenSharp.Core`'s managed `Pool<BufferCell>`, with the ring in a managed array
rented from `ArrayPool<T>` (a managed lease holds an array reference, which can't live in native memory).

- **Allocating a line:** where the baseline writes `new BufferLine`, it calls `pool.New()`.
- **Dropping a line:** it disposes the lease, which returns the slot to the pool.
- **Resize:** slots are as long as the widest the terminal has been, so a resize only needs a new pool when lines
  outgrow the slots or outnumber them.

The native allocators lived in `KeenSharp.Core` at the time and are now the optional `KeenSharp.Native`. It is plain
C#, and it is itself allocation-free and was checked by the verifier: `NativePool<T>`/`NativeLease<T>` (fixed slots over one native block, with an
in-use flag per slot so a double return throws) and `NativeArena` (chunked bump allocation). `KeenSharp.Core` now holds
the managed default: `Pool<T>`/`Lease<T>` over `ArrayPool<T>` and `Arena` over pooled byte chunks.

**What the tools caught**

- **Strict Patina** flagged the native allocations as escaping to fields that didn't own them (PAT005). The fix was
  `[Owns]` on the three pointer fields.
- **Strict Patina** also flagged a `Dispose` that released them only on some paths (PAT006), because an early
  `return` skipped two of the frees. It now frees all three on every path.
- **Strict Patina** on the allocators flagged implicit moves of their owned pointers (PAT010, then PAT002 for the
  uses after them). The fix was freeing through the fields directly.
- **Patina** also treats an arena allocation as a view into the arena, so returning one past the arena's scope is
  PAT021. That is half of the "allocation can't outlive its allocator" rule, working without changes.
- **Patina missed** a planted lease leak in the native-pool variant (now `CellBuffer.NativePooled`), because the lease sits in a native array behind a
  raw pointer. The tests' lease-count invariant caught it (42 failing tests).
- **The allocation verifier** (now the optional analyzer) found nothing to reject in the final code. A planted
  `new List<int>()` was reported as KS001 at the right file and line. In the allocator library it listed the three
  exempted members, so the exceptions stayed visible.

## Not covered by the spike

- **Cut from the baseline:** reflow on resize, left/right margins, images, hyperlinks, sized text and grapheme
  clusters. The `CellBuffer.Baseline` README lists them.
- **No VT parser:** the benchmarks drive the buffer directly, not through a parser.
- **Single machine:** the numbers come from one laptop, and its run-to-run variance is visible in the error
  columns.

## Milestone 2: the Keen# port

`spike/CellBuffer.Keen` is `CellBuffer.Pooled` written in Keen# (`KeenTerminal.ks`, no hand-written `Dispose`
calls), compiled by the Keen# compiler and clean under the allocation check (96 methods, 0 violations, nothing exempted). It
passes the same behavior tests, differential fuzzer and allocation tests. Against the hand-written `Pooled` it
allocates the same (nothing in steady state) and runs within noise on print, erase, resize and scroll at capacity;
region scrolls and scroll-downs are 9–15% slower (line moves go through `Own.Take` and `Drop.Replace`). Numbers and
settings are in [milestone2.md, "Phase 2 as built"](milestone2.md#phase-2-as-built).

