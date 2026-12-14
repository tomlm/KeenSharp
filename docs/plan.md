# KeenSharp plan

Dec 13, 2026. Tracks [design.md](design.md) milestones against what is built. Milestone 1 results so far are in
[spike-results.md](spike-results.md).

## Milestone 1: plain C# with Patina and Patina.Runtime (closed Dec 13, 2026)

Every exit criterion is met; see [spike-results.md](spike-results.md).

The design's milestone 1 has grown since the first spike: it now includes explicit allocators and allocator
lifetime rules. Since the Dec 13 design update, those allocators sit over managed pools by default, and native
allocators are the optional `KeenSharp.Native` (design milestone 6, pulled forward because the spike already had them).
The IL allocation check that milestone 1 built has since left the language (decision 7): it is the optional
`KeenSharp.Analyzers.Allocations`.

| Design item | Status | Where |
| --- | --- | --- |
| Patina strict mode turns ownership warnings into errors | Done | Patina.NET 1.1.0, `PatinaStrict=true` ([PR #3](https://github.com/tomlm/Patina.NET/pull/3)) |
| Strict rules: values from an allocator cannot outlive it | Done | Patina 1.2.0: `[return: AllocatedFrom]` on `New()` (PAT025), `[InvalidatesBorrows]` on `Reset()` (PAT002 after reset); tested over managed and native allocators in `OwnershipRulesTests` |
| Strict rules: pool leases must be returned or moved | Done with existing rules | PAT001/PAT002/PAT004/PAT008/PAT010 on `Lease<T>` and `NativeLease<T>`, covered by `OwnershipRulesTests` |
| Explicit allocators over managed pools: `using var pool = new Pool<Buffer>(...); var buf = pool.New();` | Done | `KeenSharp.Core`: `Pool<T>`/`Lease<T>` over a private `ArrayPool<T>`, allocation-free double-return detection |
| Bump arena | Done | `KeenSharp.Core`: `Arena` over chunks from `ArrayPool<byte>.Shared` (managed); `KeenSharp.Native`: `NativeArena` |
| Native allocators (design milestone 6, optional) | Done, pulled forward | `KeenSharp.Native`: `NativePool<T>`, `NativeLease<T>`, `NativeArena`, `NativeHeap`, `IAllocator`, `NativeMemoryManager<T>` |
| Optional generator: `[Allocator<Pool<Buffer>>(...)]` emits the pool field, helpers and Dispose | Not started (optional) | Patina.Generators |
| IL check: flags allocations outside recognized pools | Done, then made optional (decision 7) | `src/KeenSharp.Analyzers.Allocations` (was `KeenSharp.Verifier`): KS001-KS005 as warnings in marked members |
| One real workload rewritten under these rules | Done, three times | `spike/CellBuffer.NoGC` (one native slab), `spike/CellBuffer.Pooled` (the baseline's line-per-object shape over the managed `Pool<BufferCell>`) and `spike/CellBuffer.NativePooled` (the same over `NativePool<BufferCell>`) |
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
4. **Allocation analyzer: allocations inside other assemblies.** The analyzer reads one assembly's IL, so a marked
   member calling another assembly's method that allocates (such as `NativeMemoryManager<T>.Create`) isn't reported
   unless that method is on the allocating-members list. Metadata marking which public members allocate would close
   the gap. Optional tooling, so low priority (decision 7).
5. **The optional allocator generator.** Not needed so far: each spike type has one pool field and one `Dispose`.
6. **mimalloc** as an optional `KeenSharp.Native` backend: deferred (it needs a native binary).

## Milestone 2 onward: notes from the design update

- **Front end:** Razor-style. `.ks` desugars at the token level to marker C# (`__Move`, `__Alloc`), stock
  Roslyn binds and emits, and `#line` maps everything back. No Roslyn fork unless diagnostics demand one.
- **Patina:** the ownership checker runs on the desugared C#, so milestone 1's Patina work (strict mode,
  allocator rules) carries straight into milestone 2.
- **Allocation checking** is not a pipeline step (decision 7). The former verifier is the optional
  `KeenSharp.Analyzers.Allocations`.
- **Keywords:** `move` and `take`, plus `new(x)` to allocate from an allocator. `my`, `scope:label`, `gc { }`, `using new`
  routing and `uses allocator` are dropped. Ownership is inferred from types.

## Sample: binary-trees (Dec 2026)

[benchmarks/BinaryTrees](../benchmarks/BinaryTrees/README.md) is the Benchmarks Game's binary-trees in four forms. The
first is the target Keen# program, `binarytrees.ks`, which the compiler builds since milestone 2's phase 3, with each
backing (`BinaryTrees.Keen`, `BinaryTrees.KeenNative`). The others are the published fastest
C# program (the GC baseline), and the `.ks` file lowered by hand for the managed backing (`new Arena()`,
project `BinaryTrees.PooledGC`) and the native one (`new NativeArena()`, project `BinaryTrees.NoGC`). Both make
no GC allocations after warm-up. Rust #5 (bumpalo) is there for comparison. `run-binarytrees.ps1` runs them all (JIT, NativeAOT, Rust) and
tabulates time, CPU, peak working set and GC counts. KeenSharp.Core gained `ObjectArena<T>`, a typed arena of reusable
objects; since the explicit allocators (decision 9) it is internal, the per-class building block inside `Arena`.

Follow-ups:

1. **Compiler features for `binarytrees.ks`**: milestone 2, phase 3 (the README lists them in detail). They
   include owned classes allocated from a scope allocator, constructors run on allocator memory, owned
   self-referential fields, drop elision for arena values, arena hoisting out of loops, and the native
   class-to-struct lowering. They also needed an answer to design.md's open question on a callee using its caller's
   allocator: first `uses allocator`, then an explicit generic arena parameter (decision 9).
2. **Recognize `ObjectArena<T>` as a pool.** Done: it was in `recognized-pools.txt`; `InstancePool<T>` replaced it when
   `ObjectArena<T>` became internal.
3. **Record the n = 21 measurements.** Done (Dec 14, 2026): hyperfine results in the benchmark's README, against
   like-for-like Rust programs.

## Decisions

1. **How the workload uses the allocators:** variants that keep the baseline's line-object shape with each line
   leased from a pool (Dec 13, 2026): `CellBuffer.Pooled` over the managed default and
   `CellBuffer.NativePooled` over the native pool.
2. **Where the allocators live** (revised Dec 13, 2026, with the design's "managed by default, native optional"):
   - **Managed, the default:** `KeenSharp.Core`, Keen#'s core library. `Pool<T>`/`Lease<T>`
     over `ArrayPool<T>` and `Arena` over pooled byte chunks. v1 adds no custom memory management to the default path.
   - **Native, optional:** `KeenSharp.Native` (`NativePool<T>`, `NativeLease<T>`, `NativeArena`, `NativeHeap`,
     `IAllocator`, `NativeMemoryManager<T>`). It references `KeenSharp.Core` for the one
     `DebugGuards` switch.
   - Patina.Runtime stays a set of annotated wrappers over standard .NET pooling, and its pools are recognized by the
     allocation analyzer. Patina is at 1.2.0.
3. **Allocator API vocabulary:** `pool.New()`/`TryNew()`, not `Rent()`/`Return()` (Dec 13, 2026). Keen# releases
   values when they go out of scope, so the API only names creation; `Dispose()` is the hook `using` (and later the
   compiler) calls to return the slot. It matches the design's `pool.New()` and lowers directly from `new T()`.

4. **Verifier levels** (Dec 13, 2026; superseded by decision 7): the assembly attribute declares the level, `[assembly: PooledGC]` (default
   target) or `[assembly: NoGC]` (opt-in); both is KS000, neither is unchecked unless `--all` (which checks at
   `PooledGC`). KS001-KS005 run at both levels; KS006 rejects calls into recognized managed pools
   (`recognized-pools.txt`) at `NoGC` only. `MemoryPool<T>.Rent` and CommunityToolkit's `MemoryOwner<T>.Allocate`
   allocate an owner object per call, so they are KS004 at both levels rather than allowed pool calls.
5. **Build property** (superseded by decision 7): `<KeenSharpVerifyLevel>PooledGC|NoGC</KeenSharpVerifyLevel>` replaces `<KeenSharpNoGC>`. It turns
   the tooling on (annotations, strict Patina, verifier) and tells the verifier which level to expect; the attribute
   stays the source of truth, and a mismatch fails the build (KS000).
6. **Managed pool backing:** each `Pool<T>` rents from a private `ArrayPool<T>.Create(slotLength, capacity)`, not
   `ArrayPool<T>.Shared`: the private pool keeps every returned array, so a steady state of up to `Capacity` leases
   never allocates, and nothing outside can return into it. Double returns are caught by a per-slot return count
   carried in the lease (always on, allocation-free).
7. **Allocation verification leaves the language** (Dec 14, 2026). The language is C# plus `move`, `take` and
   `using new` / `new(x)` (`using new` was removed later; decision 9). There are no levels (`[assembly: PooledGC]`, `[assembly: NoGC]`), no `[AllowGC]` and no
   `gc { }`: GC allocations are allowed anywhere, as in C#. Managed or native is chosen only where memory is allocated
   (`using new Arena()` or `using new NativeArena()`), which is where the speed comes from. The IL verifier becomes the
   optional `KeenSharp.Analyzers.Allocations`, which warns about GC allocations in members and types marked
   `[AllocationFree]` and is turned on per project with `<KeenSharpCheckAllocations>true</KeenSharpCheckAllocations>`.
   KS006 and the level checks are gone. Ownership checking (Patina strict, as errors) is unchanged.
8. **Source extension** (Dec 15, 2026): the source extension is `.ks` (was `.keen`); the `KS` prefix matches the
   allocation rules. Note: `.ks` is also used by Red Hat Kickstart files and some Java keystores, so editors may
   mislabel it until a Keen# grammar exists.
9. **Explicit allocators** (Dec 14, 2026; supersedes the scope routing in decision 7). Every allocation says
   where its memory comes from: `new T()` is the GC heap, as in C#, and `new(x) T()` / `new(x) T[n]` take memory
   from the allocator `x`; the only implicit thing is drops. Allocators are ordinary owned locals and fields, and pass
   to other methods as generic struct parameters (`ref TArena a` where `TArena : struct, IArena`). Removed: `using new`
   at block and class scope, the resolution order, named vs unnamed allocators, `uses allocator`, `new(heap)`, and
   KEEN005/KEEN009 (retired); leftovers are KEEN011/KEEN012 with the fix in the message. Users pick between two
   concepts, an arena (freed all at once, objects shared inside it) and a pool (each object or buffer owned and freed
   on its own): `Arena`, `NativeArena`, `Pool<T>`, `NativePool<T>`, `InstancePool<T>` (with a thread-safe `.Shared`),
   `Lease<T>.Rent(n)`. There is no shared arena. The interfaces are `IArena`, `IBufferPool<T>` and `IInstancePool<T>`;
   `ObjectArena<T>` is internal to `Arena`. Patina 1.4.1 added PAT035 (an arena object used after `Reset()`). See
   milestone2.md, "Explicit allocators".

## Housekeeping

- Commit the `milestone1-spike` branch and open a PR; CI runs on it for the first time.
- design.md, Naming: the "Scope decides." tagline went with scope routing (decision 9). (The earlier notes about Patina.Runtime as the
  allocators' home, the duplicated sentence about the zero-GC marker and the `` `m``ove `` typo were fixed by the Dec 13 design update.)
