# KeenSharp plan

Dec 13, 2026. Tracks [design.md](design.md) milestones against what is built. Milestone 1 results so far are in
[spike-results.md](spike-results.md).

## Milestone 1: plain C# with Patina and Patina.Runtime

The design's milestone 1 has grown since the first spike: it now includes explicit allocators and allocator
lifetime rules.

| Design item | Status | Where |
| --- | --- | --- |
| Patina strict mode turns ownership warnings into errors | Done | Patina.NET 1.1.0, `PatinaStrict=true` ([PR #3](https://github.com/tomlm/Patina.NET/pull/3)) |
| Strict rules: values from an allocator cannot outlive it | Not started | Patina (new rule; needs an owned value linked to a second owner in the flow analysis) |
| Strict rules: pool leases must be returned or moved | Done with existing rules | PAT001/PAT002/PAT004/PAT008/PAT010 on `Lease<T>`, covered by `RuntimeTypesTests` |
| Explicit allocators: `using var pool = new Pool<Buffer>(...); var buf = pool.New();` | Done | `KeenSharp.Core`: `Pool<T>`, `Lease<T>` (moved from Patina.Runtime; Patina PR #4 closed) |
| Bump arena | Done | `KeenSharp.Core`: `Arena` |
| Optional generator: `[Allocator<Pool<Buffer>>(...)]` emits the pool field, helpers and Dispose | Not started (optional) | Patina.Generators |
| IL check rejects `newobj` of reference types, `box`, `newarr` | Done, plus allocating BCL calls and string literals | `src/KeenSharp.Verifier`, rules KS001-KS005 |
| One real workload rewritten under these rules | Done, twice | `spike/CellBuffer.NoGC` (one native slab) and `spike/CellBuffer.Pooled` (the baseline's line-per-object shape, lines leased from `Pool<BufferCell>`) |
| Benchmark: flat GC allocations, equal or better throughput | Done; one scenario inconclusive | [spike-results.md](spike-results.md) |
| A list of the friction only a compiler fixes | Draft below | This file, then spike-results.md |

### Remaining work

1. **Patina rule: a lease cannot outlive its pool.**
   - A lease from `pool.New()` must not be stored anywhere that outlives `pool`, or returned past it.
   - Disposing a pool while a lease from it is live is an error. Today only the debug guards catch it, at run time.
   - Arenas are half done already: an `Arena` allocation is a `Span`, which Patina treats as a view into the arena,
     so returning or storing one past the arena's scope is PAT021 (tested in `KeenSharp.Core.Tests`). Using a span
     after `arena.Reset()` is not caught yet, because `Reset` is not a release.
   - Strict mode raises all of these to errors.
   - Patina's view tracking (PAT021) is the nearest existing model, but views own nothing. A lease owns its slot
     and depends on its pool, so the flow analysis has to link an owned value to a second owner.
2. **Ownership through pointers.** Patina doesn't track owned values stored behind raw pointers (see the friction
   list). Decide whether that is a Patina feature or something only the KeenSharp compiler can do.
3. **Friction list.** Move the list below into spike-results.md as the milestone's exit write-up.
4. **The optional generator,** only if the friction list shows hand-written pool fields and Dispose ordering
   are a real cost. So far it hasn't: each spike type has one pool field and one Dispose.
5. **Patina rule: move-only types and generics** (design.md, "Move-only types and generics").
   - A `[MoveSafe]` attribute for generic type parameters: the generic never duplicates a `T`, it only moves it.
   - Passing an `[Owned]` (move-only) type to a type parameter that isn't `[MoveSafe]` is an error in strict mode.
   - Inside a `[MoveSafe]` generic, an implicit copy of a `T` is an error.
   - Open point: a type parameter used only by `ref` never copies (`AllocAssert.Zero<TState>(ref TState, ...)` takes
     the spike's owned grid that way), so either the rule allows it or such helpers need `[MoveSafe]`.
   - An annotation pack for the BCL generics that never duplicate `T` (`Span<T>`, `ReadOnlySpan<T>` as borrows).
6. **`KeenSharp.Core`: `IAllocator` and `MemoryManager<T>`** (design.md, "Allocator kinds").
   - An `IAllocator` interface over the heap, `Pool<T>` and `Arena`, so `new(x) T()` has one lowering target.
   - A `MemoryManager<T>` over native buffers, so they reach `Memory<T>`-based APIs (`Stream.ReadAsync` and so on).
   - mimalloc as an optional heap backend, behind the same interface.
   - **Status (Dec 13, 2026):** `IAllocator` (`Allocate(size, alignment)` zeroed, `Free`, `FreesIndividually`) is in
     `KeenSharp.Core`, with `NativeHeap` (stateless, over `NativeMemory.AlignedAlloc`), `Arena` (any power-of-two
     alignment; `Free` is a no-op) and `Pool<T>` (a block is a whole slot; `Free` finds the slot from the address)
     implementing it. `Allocator.New<T, TAlloc>(ref alloc)` / `Allocator.Drop` is the lowering target for
     `new(x) T()`, zero-GC through constrained generics. `NativeMemoryManager<T>` bridges native blocks and leases
     to `Memory<T>`: created once (`[AllowGC]` on `Create`), re-pointed with `Retarget` without allocating.
     mimalloc is deferred: it needs a native binary.
   - **Footprint harness:** `benchmarks/CellBuffer.Footprint` runs the three CellBuffer variants through a mixed
     workload under the JIT and as NativeAOT (`run-footprint.ps1`). Numbers not recorded yet; run on a quiet machine.

### Friction list (draft)

These came up while writing `CellBuffer.NoGC`, `CellBuffer.Pooled` and the `KeenSharp.Core` allocators. Each is something the KeenSharp compiler removes.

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
| **Ownership behind pointers is invisible.** `CellBuffer.Pooled` stores each line's lease in a native array of line structs. Patina can't follow ownership through a raw pointer, so a planted leak (a region scroll that never returned its lease) built cleanly; only the tests' lease-count invariant caught it. | Owned fields and collections of owned values are part of the type system, so the compiler drops and checks them. |
| **Pointer idioms fight the analyzer.** `Own.Take` is generic and can't take a pointer, and Patina counts a pointer cast (`(byte*)state`) as a move. The allocators had to free through their fields directly and compute offsets inline. | Owned classes are written as classes; the pointers only exist in the lowered C#. |
| **Struct constructors.** `new Arena()` silently skipped a constructor whose parameters were all optional and produced an arena with no memory, caught only by a test. | Owned `class` construction always runs a constructor. |
| **Fixed-size slots.** A pool's slot length is fixed, so a terminal resize to a new width needed a design choice. The first version took every line from a new pool on a width change, and was 2× slower than the baseline. The fix makes slots longer than lines and keeps the pool. | `new Line()` from a scope's allocator; how slots are sized is the allocator's business. |

## Milestone 2 onward: notes from the design update

- **Front end:** Razor-style. `.keen` desugars at the token level to marker C# (`__Move`, `__Alloc`, `gc`
  blocks), stock Roslyn binds and emits, and `#line` maps everything back. No Roslyn fork unless diagnostics
  demand one.
- **Patina:** the ownership checker runs on the desugared C#, so milestone 1's Patina work (strict mode,
  allocator rules) carries straight into milestone 2.
- **Verifier:** step 6 of the pipeline is the existing `keensharp-verify`. `gc { }` blocks will need a
  marker it can see at block level; today `[AllowGC]` works per member.
- **Keywords:** `move`, `take`, `gc { }`. `my` and `scope:label` are dropped. Ownership is inferred from types.

## Decisions

1. **How the workload uses the allocators:** a second NoGC variant, `CellBuffer.Pooled`, that keeps the
   baseline's line-object shape with each line leased from a pool (Dec 13, 2026).
2. **Where the allocators live:** `KeenSharp.Core`, Keen#'s core library, next to the system types the language will
   build on (Dec 13, 2026). The design said Patina.Runtime, but native allocators belong with the compiler that
   lowers `new` to them, and Patina.Runtime stays a set of annotated wrappers over standard .NET pooling. Patina PR #4
   was closed. Patina stays at 1.1.0 (strict mode).
3. **Allocator API vocabulary:** `pool.New()`/`TryNew()`, not `Rent()`/`Return()` (Dec 13, 2026). Keen# releases
   values when they go out of scope, so the API only names creation; `Dispose()` is the hook `using` (and later the
   compiler) calls to return the slot. It matches the design's `pool.New()` and lowers directly from `new T()`.

## Housekeeping

- Commit the `milestone1-spike` branch and open a PR; CI runs on it for the first time.
- design.md still names Patina.Runtime as the home of the allocators ("Patina.Runtime's allocators are the
  foundation", and in milestones 1 and 3); they are in `KeenSharp.Core` now.
- design.md, Naming: the "GC-free libraries carry `[assembly: NoGC]`..." sentence appears twice, and the taglines
  still include "Scope decides.".
- design.md, line 443: the Annotations row reads `` `m``ove, take` ``, which looks like a typo for `` `move`, `take` ``.
