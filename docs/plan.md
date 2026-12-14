# KeenSharp plan

Dec 13, 2026. Tracks [design.md](design.md) milestones against what is built. Milestone 1 results so far are in
[spike-results.md](spike-results.md).

## Milestone 1: plain C# with Patina and Patina.Runtime (closed Dec 13, 2026)

Every exit criterion is met; see [spike-results.md](spike-results.md).

The design's milestone 1 has grown since the first spike: it now includes explicit allocators and allocator
lifetime rules. Since the Dec 13 design update, those allocators sit over managed pools by default, the IL check runs at
the `PooledGC` level, and native allocators are the optional `KeenSharp.Native` (design milestone 6, pulled forward
because the spike already had them).

| Design item | Status | Where |
| --- | --- | --- |
| Patina strict mode turns ownership warnings into errors | Done | Patina.NET 1.1.0, `PatinaStrict=true` ([PR #3](https://github.com/tomlm/Patina.NET/pull/3)) |
| Strict rules: values from an allocator cannot outlive it | Done | Patina 1.2.0: `[return: AllocatedFrom]` on `New()` (PAT025), `[InvalidatesBorrows]` on `Reset()` (PAT002 after reset); tested over managed and native allocators in `OwnershipRulesTests` |
| Strict rules: pool leases must be returned or moved | Done with existing rules | PAT001/PAT002/PAT004/PAT008/PAT010 on `Lease<T>` and `NativeLease<T>`, covered by `OwnershipRulesTests` |
| Explicit allocators over managed pools: `using var pool = new Pool<Buffer>(...); var buf = pool.New();` | Done | `KeenSharp.Core`: `Pool<T>`/`Lease<T>` over a private `ArrayPool<T>`, allocation-free double-return detection |
| Bump arena | Done | `KeenSharp.Core`: `Arena` over chunks from `ArrayPool<byte>.Shared` (managed); `KeenSharp.Native`: `NativeArena` |
| Native allocators (design milestone 6, optional) | Done, pulled forward | `KeenSharp.Native`: `NativePool<T>`, `NativeLease<T>`, `NativeArena`, `NativeHeap`, `IAllocator`, `NativeMemoryManager<T>` |
| Optional generator: `[Allocator<Pool<Buffer>>(...)]` emits the pool field, helpers and Dispose | Not started (optional) | Patina.Generators |
| IL check at the `PooledGC` level: flags allocations outside recognized pools | Done | `src/KeenSharp.Verifier`: KS001-KS005 at both levels, KS006 (managed pool in a `NoGC` assembly) at the `NoGC` level |
| One real workload rewritten under these rules | Done, three times | `spike/CellBuffer.NoGC` (one native slab), `spike/CellBuffer.Pooled` (the baseline's line-per-object shape over the managed `Pool<BufferCell>`, `PooledGC`) and `spike/CellBuffer.NativePooled` (the same over `NativePool<BufferCell>`, `NoGC`) |
| Benchmark: flat steady-state allocations, equal or better throughput | Done | [spike-results.md](spike-results.md): BenchmarkDotNet over all four versions, plus JIT and NativeAOT footprint runs |
| A list of the friction only a compiler fixes | Done | [spike-results.md](spike-results.md), "Friction only a compiler fixes" |

### Follow-ups from milestone 1

These don't block milestone 2; most become easier or unnecessary once the compiler exists.

1. **Ownership inside pointers and array elements.** Patina doesn't track owned values stored behind raw pointers
   or in array elements, so `NativePooled` and `Pooled` keep their leases unchecked there (planted leaks were caught
   only by tests). Decide whether Patina should learn owned collections, or leave it to the Keen# compiler, whose
   owned collections make it a type-system fact.
2. **Faster managed pool.** The managed `Pool<T>` goes through its own `ArrayPool<T>` instance, whose locking makes
   rent and return 2–2.5× slower than the native pool (region scroll, scroll-down). A single-threaded free list of
   arrays inside `Pool<T>` would likely close the gap, at the cost of not building on `ArrayPool` for this type.
3. **`[MoveSafe]` body checking.** PAT026 checks call sites only; checking that a `[MoveSafe]` generic really never
   copies its `T` is future Patina work (documented in PAT026.md).
4. **Verifier: allocations hidden behind `[AllowGC]` members in other assemblies.** A NoGC assembly calling
   `NativeMemoryManager<T>.Create` isn't flagged, because the `[AllowGC]` sits inside `KeenSharp.Native`. Let
   `[AllowGC]` on a public member make its callers' calls count as allocations (or report them as a new rule).
5. **The optional allocator generator.** Not needed so far: each spike type has one pool field and one `Dispose`.
6. **mimalloc** as an optional `KeenSharp.Native` backend: deferred (it needs a native binary).

## Milestone 2 onward: notes from the design update

- **Front end:** Razor-style. `.keen` desugars at the token level to marker C# (`__Move`, `__Alloc`, `gc`
  blocks), stock Roslyn binds and emits, and `#line` maps everything back. No Roslyn fork unless diagnostics
  demand one.
- **Patina:** the ownership checker runs on the desugared C#, so milestone 1's Patina work (strict mode,
  allocator rules) carries straight into milestone 2.
- **Verifier:** step 6 of the pipeline is the existing `keensharp-verify`. `gc { }` blocks will need a
  marker it can see at block level; today `[AllowGC]` works per member.
- **Keywords:** `move`, `take`, `gc { }`. `my` and `scope:label` are dropped. Ownership is inferred from types.

## Sample: binary-trees (Dec 2026)

[benchmarks/BinaryTrees](../benchmarks/BinaryTrees/README.md) is the Benchmarks Game's binary-trees in four forms. The
first is the target Keen# program, `binarytrees.keen`, which doesn't compile yet. The others are the published fastest
C# program (the GC baseline), and the `.keen` file lowered by hand at `PooledGC` and at `NoGC`. Both lowerings verify
clean. Rust #5 (bumpalo) is there for comparison. `run-binarytrees.ps1` runs them all (JIT, NativeAOT, Rust) and
tabulates time, CPU, peak working set and GC counts. KeenSharp.Core gained `ObjectArena<T>`, a typed arena of reusable
objects, which is the `PooledGC` lowering target for owned classes from an arena.

Follow-ups:

1. **Compiler features for `binarytrees.keen`**, all beyond milestone 2 (the README lists them in detail). They
   include owned classes allocated from a scope allocator, constructors run on allocator memory, owned
   self-referential fields, drop elision for arena values, arena hoisting out of loops, and the `NoGC`
   class-to-struct lowering. They also need an answer to design.md's open question on a callee using its caller's
   allocator (`uses allocator`).
2. **Verifier: recognize `ObjectArena<T>`.** Add `KeenSharp.ObjectArena`1::*` to `recognized-pools.txt`, so a `NoGC`
   assembly calling it fails with KS006 the way `Arena` does. It was left out to keep this branch out of
   `src/KeenSharp.Verifier` while the compiler work changes it. Today a `NoGC` caller isn't flagged: the growth
   allocations sit behind `[AllowGC]` inside KeenSharp.Core (follow-up 4 above).
3. **Record the n = 21 measurements** in spike-results.md, or a results page of their own, once they are run on a
   quiet machine.

## Decisions

1. **How the workload uses the allocators:** variants that keep the baseline's line-object shape with each line
   leased from a pool (Dec 13, 2026): `CellBuffer.Pooled` over the managed default (`PooledGC`) and
   `CellBuffer.NativePooled` over the native pool (`NoGC`).
2. **Where the allocators live** (revised Dec 13, 2026, with the design's "managed by default, native optional"):
   - **Managed, the default:** `KeenSharp.Core`, Keen#'s core library, at `[assembly: PooledGC]`. `Pool<T>`/`Lease<T>`
     over `ArrayPool<T>` and `Arena` over pooled byte chunks. v1 adds no custom memory management to the default path.
   - **Native, optional:** `KeenSharp.Native` (`NativePool<T>`, `NativeLease<T>`, `NativeArena`, `NativeHeap`,
     `IAllocator`, `NativeMemoryManager<T>`), at `[assembly: NoGC]`. It references `KeenSharp.Core` for the one
     `DebugGuards` switch.
   - Patina.Runtime stays a set of annotated wrappers over standard .NET pooling, and its pools are recognized by the
     verifier. Patina is at 1.2.0.
3. **Allocator API vocabulary:** `pool.New()`/`TryNew()`, not `Rent()`/`Return()` (Dec 13, 2026). Keen# releases
   values when they go out of scope, so the API only names creation; `Dispose()` is the hook `using` (and later the
   compiler) calls to return the slot. It matches the design's `pool.New()` and lowers directly from `new T()`.

4. **Verifier levels** (Dec 13, 2026): the assembly attribute declares the level, `[assembly: PooledGC]` (default
   target) or `[assembly: NoGC]` (opt-in); both is KS000, neither is unchecked unless `--all` (which checks at
   `PooledGC`). KS001-KS005 run at both levels; KS006 rejects calls into recognized managed pools
   (`recognized-pools.txt`) at `NoGC` only. `MemoryPool<T>.Rent` and CommunityToolkit's `MemoryOwner<T>.Allocate`
   allocate an owner object per call, so they are KS004 at both levels rather than allowed pool calls.
5. **Build property:** `<KeenSharpVerifyLevel>PooledGC|NoGC</KeenSharpVerifyLevel>` replaces `<KeenSharpNoGC>`. It turns
   the tooling on (annotations, strict Patina, verifier) and tells the verifier which level to expect; the attribute
   stays the source of truth, and a mismatch fails the build (KS000).
6. **Managed pool backing:** each `Pool<T>` rents from a private `ArrayPool<T>.Create(slotLength, capacity)`, not
   `ArrayPool<T>.Shared`: the private pool keeps every returned array, so a steady state of up to `Capacity` leases
   never allocates, and nothing outside can return into it. Double returns are caught by a per-slot return count
   carried in the lease (always on, allocation-free).

## Housekeeping

- Commit the `milestone1-spike` branch and open a PR; CI runs on it for the first time.
- design.md, Naming: the taglines still include "Scope decides.". (The earlier notes about Patina.Runtime as the
  allocators' home, the duplicated NoGC sentence and the `` `m``ove `` typo were fixed by the Dec 13 design update.)
