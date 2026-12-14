# Milestone 1 spike results

**The claim:** plain C#, written under strict Patina ownership rules and checked by the IL verifier, can run a real
workload with zero GC allocations and equal or better throughput.

**The workload:** the XTerm.NET terminal cell buffer, in three versions:

- **`CellBuffer.Baseline`:** a trimmed copy with its allocation behavior unchanged. Lines are GC objects in a ring.
- **`CellBuffer.NoGC`:** a rewrite that puts every line in one native block; a line is a slot number.
- **`CellBuffer.Pooled`:** keeps the baseline's shape, but every line is a `Lease<BufferCell>` from a `KeenSharp.Core`
  `Pool<BufferCell>`. This is what Keen#'s `class Line` with a pool allocator lowers to.

## Result

| Exit criterion | Status |
| --- | --- |
| Builds with `[assembly: NoGC]`, `PatinaStrict=true` and the verifier | Met for both rewrites: NoGC 91 methods, Pooled 89, `KeenSharp.Core` 46 (three `[AllowGC]` sites: two panic messages and an AppContext switch read). 0 violations. |
| Zero GC allocations on every operation | Met: `Allocated` is 0 for both rewrites in every benchmark row below, and `AllocAssert.Zero` holds in tests |
| Same behavior as the baseline | Met: shared behavior tests run against all three, plus a differential fuzzer that compares full state after every step (40 seeds × 500 operations per rewrite). For Pooled it also checks that leases out always equal lines held. |
| Equal or better throughput | Met, apart from one inconclusive row: both rewrites are equal or faster in 6 of 7 scenarios. Scroll-while-filling is too noisy to call, and by median it favors the baseline over Pooled. |

## Benchmarks

BenchmarkDotNet 0.15.8, .NET 10.0.16 (JIT), 13th Gen Intel Core i7-1360P (laptop), Windows 11. The grid is 240×67
with 1,000 lines of scrollback, matching XTerm.NET's `ParseBenchmarks`.

Each scenario's three columns come from the same run of the final code. The print and scroll-at-capacity rows are
from a re-run, because the full run's NoGC numbers for those two were visibly disturbed (standard deviation above
30%). Run it yourself with `dotnet run -c Release --project benchmarks/CellBuffer.Benchmarks -- --filter "*"`.

| Scenario | Baseline | NoGC | Pooled | Baseline allocated |
| --- | ---: | ---: | ---: | ---: |
| Print a full screen (wraps and scrolls every row, at capacity) | 28.51 µs | 28.33 µs (0.99) | 28.50 µs (1.00) | 0 |
| Full-screen scroll at capacity (the baseline's recycling path) | 238.0 ns | 226.2 ns (0.95) | 231.3 ns (0.97) | 0 |
| Region scroll (DECSTBM rows 1-65, the tmux shape) | 802.6 ns | 238.6 ns (0.30) | 271.2 ns (0.34) | 4,896 B per line |
| Scroll down (RI, CSI T) | 1,023.1 ns | 276.6 ns (0.27) | 330.7 ns (0.32) | 4,896 B per line |
| Erase screen (ED 2) | 15.81 µs (13.84 median) | 12.24 µs (0.81) | 12.35 µs (0.81) | 0 |
| Resize 240×67 to 200×50 and back, full scrollback | 1,127.3 µs | 338.6 µs (0.30) | 59.5 µs (0.05) | 8,873,832 B |
| Full-screen scroll while scrollback fills (per line, median) | 1.285 µs | 1.237 µs | 1.703 µs | 4,864 B per line |

Neither rewrite allocates on the GC heap in any row.

### Reading the numbers

- **Where the baseline already avoided allocation, both rewrites match it.** That covers printing, scrolling at
  capacity and erasing. XTerm.NET had already been through a zero-allocation pass for these paths.
- **Where the baseline allocates, both rewrites are about 3× faster.** Region scrolls and scroll-down splice a new
  line object into the ring and allocate about 4.8 KB per line.
  - NoGC rotates slot numbers and clears one slot.
  - Pooled does what the baseline does: it returns the dropped line's lease and takes a new one from the pool. That is a native
    free-list pop and push, so it still runs 3× faster. Keeping the line-per-object shape costs only about 13% over
    NoGC.
- **Resize:**
  - The baseline allocates a new array per line.
  - NoGC rearranges rows inside its existing block.
  - Pooled copies no cells at all: slots can be longer than lines, so narrowing uses fewer cells of each slot and
    widening pads within it, and only the small line entries move. That makes it 19× faster than the baseline.
- **Scroll while scrollback fills is inconclusive.** Each iteration starts from an empty buffer, so the benchmark
  runs only 20 single-shot iterations, and the standard deviation is as large as the mean.
  - By median, NoGC is even with the baseline and Pooled is slower (1.70 µs against 1.29 µs).
  - A likely cause is first touch: both rewrites write into native pages that have never been used, while the
    baseline allocates from GC memory that is already mapped. Pooled also zeroes each slot in `New()` before filling
    it.
  - This only happens until scrollback is full, once per session. Pre-touching the memory at construction, or
    skipping the zeroing when the caller fills the slot anyway, are the fixes to try if it matters.
- **The baseline's allocations are gen0 and gen1 garbage.** At 240 columns every new line is about 4.8 KB, and a
  resize produces about 8.9 MB. Without a GC, that becomes no pauses at all: the spike's actual goal.
- **Not measured yet:** NativeAOT and memory footprint. All of these numbers come from the JIT with dynamic
  profile-guided optimization, which can make hot loops faster than NativeAOT's ahead-of-time code. Comparing working
  set and throughput of all three under NativeAOT is the natural next benchmark.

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

`CellBuffer.Pooled.PooledTerminal` keeps the baseline's structure: a ring of line entries, each holding its cells as
a `Lease<BufferCell>` from one `Pool<BufferCell>`, plus its flags.

- **Allocating a line:** where the baseline writes `new BufferLine`, it calls `pool.New()`.
- **Dropping a line:** it disposes the lease, which returns the slot to the pool.
- **Resize:** slots are as long as the widest the terminal has been, so a resize only needs a new pool when lines
  outgrow the slots or outnumber them.

The allocators live in `KeenSharp.Core`, Keen#'s core library. It is plain C# today, and it is itself NoGC and
verified: `Pool<T>`/`Lease<T>` (fixed slots over one native block, with an in-use flag per slot so a double return
throws) and `Arena` (chunked bump allocation).

**What the tools caught**

- **Strict Patina** flagged the native allocations as escaping to fields that didn't own them (PAT005). The fix was
  `[Owns]` on the three pointer fields.
- **Strict Patina** also flagged a `Dispose` that released them only on some paths (PAT006), because an early
  `return` skipped two of the frees. It now frees all three on every path.
- **Strict Patina** on the allocators flagged implicit moves of their owned pointers (PAT010, then PAT002 for the
  uses after them). The fix was freeing through the fields directly.
- **Patina** also treats an `Arena` allocation as a view into the arena, so returning one past the arena's scope is
  PAT021. That is half of the "allocation can't outlive its allocator" rule, working without changes.
- **Patina missed** a planted lease leak in `CellBuffer.Pooled`, because the lease sits in a native array behind a
  raw pointer. The tests' lease-count invariant caught it (42 failing tests).
- **The verifier** found nothing to reject in the final code. A planted `new List<int>()` fails the build with
  `error KS001` at the right file and line. In `KeenSharp.Core` it lists the three `[AllowGC]` sites, so the
  exceptions stay visible.

## Not covered by the spike

- **Cut from the baseline:** reflow on resize, left/right margins, images, hyperlinks, sized text and grapheme
  clusters. The `CellBuffer.Baseline` README lists them.
- **No VT parser:** the benchmarks drive the buffer directly, not through a parser.
- **Single machine:** the numbers come from one laptop, and its run-to-run variance is visible in the error
  columns.
