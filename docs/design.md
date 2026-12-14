# Keen# design doc

Dec 13, 2026 · @Tom Laird-McConnell

## Summary

**Write C#. without the garbage (collection).**

Keen# code looks like ordinary C#, and that is the feature: `new`, `var`, classes and lambdas read the same, but they compile to code that makes&#32;

> **zero GC allocation**s, with **ownership and lifetimes checked by the compiler**.&#32;

Today the readable version of a C# hot path and the GC-free version are two different programs, one clean and allocating, the other full of pools, `try/finally`, guards and hand-written loops. Keen# makes them the same program.

Under the hood, memory is owned, borrowed and dropped under Rust-style rules, with scopes standing in for lifetime annotations and choosing where `new` gets its memory. The output is an ordinary .NET assembly, so any C# project can reference it as a NuGet package and teams adopt it one hot path at a time.

### Goals

- **Feels like C#.** C# syntax, parsed by Roslyn, with classes, properties, generics, LINQ-style chains and `using`.
- **Zero GC allocations in Keen# code**, enforced by the compiler and verifiable in IL.
- **Compile-time memory safety** for owned memory: no use-after-free, double free or leaks, without a GC.
- **No lifetime annotations.** Borrows are scoped and never stored, so `'a` never appears.
- **Small, fast-starting binaries**, including under NativeAOT.
- **Drop-in .NET interop.** Keen# consumes span-based .NET APIs directly and ships libraries C# can call.

### Non-goals

- Replacing C#, or running existing C# code unchanged.
- Removing the GC from the process. The runtime keeps its GC; Keen# code just never feeds it.
- A native backend or C ABI in the first version. That comes after the language settles.
- Matching Rust's full expressiveness (stored references, lifetime-generic types).

## Example: GC-free C# vs Keen#

Both versions below route frames from a socket into pooled buffers with zero GC allocations. The C# version carries its correctness in bookkeeping; the Keen# version carries it in the type system.

**Idiomatic GC-free C#** (no analyzers): `ArrayPool<byte>`, spans, a disposable struct and a pre-sized queue. After warm-up it allocates nothing.

```csharp
public struct Frame : IDisposable
{
    private byte[]? _buffer;
    private int _length;

    public static Frame Receive(Socket socket)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        int length = socket.Receive(buffer);
        return new Frame { _buffer = buffer, _length = length };
    }

    public ReadOnlySpan<byte> Data => _buffer.AsSpan(0, _length);
    public int Priority => _buffer![0];

    public void Dispose()
    {
        if (_buffer is null) return;               // guard against returning twice
        ArrayPool<byte>.Shared.Return(_buffer);
        _buffer = null;
    }
}

public sealed class Router : IDisposable
{
    private readonly Queue<Frame> _urgent = new(capacity: 64);   // pre-sized: no growth allocations

    public void Pump(Socket socket, int threshold)
    {
        while (true)
        {
            var frame = Frame.Receive(socket);     // no `using`: it might be handed off
            try
            {
                if (frame.Priority >= threshold)
                {
                    _urgent.Enqueue(frame);        // the queue now holds a copy...
                    frame = default;               // ...so clear ours, or finally returns it twice
                    continue;
                }
                Log(CountAtLeast(frame.Data, threshold));
            }
            finally
            {
                frame.Dispose();
            }
        }
    }

    // A lambda capturing `threshold` would allocate a closure and a delegate per call.
    private static int CountAtLeast(ReadOnlySpan<byte> data, int threshold)
    {
        int count = 0;
        foreach (var b in data)
            if (b >= threshold) count++;
        return count;
    }

    public void Dispose()
    {
        while (_urgent.TryDequeue(out var frame))
            frame.Dispose();                       // return every buffer still queued
    }
}
```

Nothing in C# stops `var copy = frame;`. Two structs then share one rented array, both return it, and `ArrayPool` later hands the same array to two renters: silent memory corruption. Forgetting `frame = default` does the same. Correctness rests entirely on discipline.

**Keen#:**

```csharp
public class Frame
{
    Buffer data;                               // owned; returns to whichever allocator served it
    public Frame(Buffer data) => this.data = data;   // by-value parameter takes ownership
    public Span<byte> Data => data.Span;
    public int Priority => data.Span[0];
}

public class Router
{
    using new Pool<Buffer>(capacity: 64, size: 4096);   // class-scoped, unnamed
    FrameQueue urgent = new();                 // owns frames moved into it

    public void Pump(Socket socket, int threshold)
    {
        while (true)
        {
            var frame = new Frame(new Buffer());   // Buffer comes from Router's pool
            socket.Receive(frame.Data);            // I/O is separate from allocation
            if (frame.Priority >= threshold)
            {
                urgent.Enqueue(move frame);        // fine: may live in Router's fields
                continue;
            }
            Log(frame.Data.Count(b => b >= threshold));  // struct closure
        }                                          // frame dropped here unless moved
    }
}
```

A pooled `Buffer` remembers the allocator that served it, so dropping it returns the slot to Router's pool wherever the frame ends up. Moving the frame into `urgent` is allowed because values from a class-scoped allocator may live in that instance's fields; returning one to a caller outside `Router` is an error.

Gone: the double-return guard, `try/finally`, the manual `frame = default`, the hand-written loop to dodge a closure, and both `Dispose` methods (including draining the queue). Now compile errors: copying `frame` and then using it, passing an owned value without `move`, and returning `frame.Data` out of `Pump`. Patina can catch some of the C# hazards as analyzer warnings; Keen# makes them impossible to compile.

### What only the compiler can do

|  | C# + Patina | Keen# |
| --- | --- | --- |
| Ownership checks | Analyzer warnings (suppressible) | Compiler errors |
| Drop after a conditional move | Manual flags and guards | Drop flags, automatic |
| Prevent copying owned values | Analyzer best effort | Move-only types |
| GC-free objects | Hand-written `unsafe` structs | Ordinary `class` syntax |
| Capturing lambdas | Allocate unless hand-rolled | Struct closures automatically |
| `new T()` from a scoped allocator | Helper calls (`NewBuffer()`) | Plain `new`, resolved by scope |

## Background and prior art

No shipping language combines C# syntax, compile-time ownership checks and no GC. Each neighbor below has one or two of the three.

| Project | C#-like syntax | No GC | Compile-time ownership | Notes |
| --- | --- | --- | --- | --- |
| [Beef](https://www.beeflang.org/docs/language-guide/memory/) | Yes | Yes | No | Manual `new`/`delete`, `scope` allocations, custom allocators; leak and use-after-free checks at runtime, in debug builds |
| [bflat / Zero C#](https://flattened.net/) | Yes (real C#) | Yes, with `zerolib` | No | Strips the GC but gives no safety model; most of the BCL is unavailable |
| [Midori M#](https://joeduffyblog.com/2015/12/19/safe-native-code) | Yes | No | Partial | Microsoft Research C# dialect with uniqueness and immutability permissions; never released |
| Unity HPC# / Burst | Yes (subset) | Yes | No | No managed objects, `NativeArray<T>` with explicit `Dispose`; safety checks run in the editor only |
| Swift, Hylo, Mojo | No | Yes | Yes | Ownership with familiar syntax; Hylo avoids lifetime annotations by banning stored references |
| Rust | No | Yes | Yes | The model Keen# borrows from, minus lifetimes |

Microsoft is also redefining `unsafe` in C# as a caller-facing contract, opt-in in .NET 11 and production in .NET 12 ([Improving C# memory safety](https://devblogs.microsoft.com/dotnet/improving-csharp-memory-safety/)). Under that model `NativeMemory` is unsafe, so Keen#'s owned types are safe boundaries over unsafe memory, with the borrow checker discharging the obligation.

## Language model

Every value has exactly one owner, borrows last no longer than the scope that created them, and owned values drop automatically at scope exit.

### Ownership is inferred from types

There is no ownership marker on declarations. A binding owns its value when the value's type is owned (a Keen# `class`, or a `struct` holding owned fields), borrows when the type is a borrow (`Span<T>`, a `ref struct`, a `ref` or `in` return), and is a plain value otherwise. Explicit markers appear only where control changes hands.

```csharp
var buf = pool.New();            // Buffer is owned → buf owns it
var span = buf.AsSpan();         // Span<byte> → borrow, cannot escape
Fill(ref buf);                   // exclusive borrow
var n = Count(in buf);           // shared borrow
Send(move buf);                  // ownership leaves; buf is dead
// no drop here: Send now owns it
```

The IDE shows ownership instead of the syntax: semantic highlighting for owned locals and an inlay hint where a value is dropped.

### Keywords

Three keywords are new. Everything else is C# syntax with a precise ownership meaning.

| New keyword | Meaning | Example |
| --- | --- | --- |
| `move` | Transfer ownership; the source is dead afterwards | `queue.Enqueue(move frame);` |
| `take` | Move a value out of a field, leaving it empty | `using (take this.pool) { ... }` |
| `gc { }` | Escape hatch: GC allocation allowed inside | `gc { var client = new HttpClient(); }` |

| C# keyword | In C# | In Keen# |
| --- | --- | --- |
| `using` | Dispose at scope end | Own and free at scope end; with an allocator, also routes `new` (block, class field, or bare `using new Pool<T>(...);`) |
| `new` | GC allocation | Allocation from the nearest allocator; `new(heap) T()` overrides |
| `class` | GC reference type | Uniquely owned, move-only, native memory |
| `struct` | Copied value | Copied if it holds nothing owned, otherwise move-only |
| `ref` / `in` | By-reference parameters | Exclusive / shared borrows |
| `scoped`, `ref struct` | Non-escaping references | Same; the basis of the no-lifetimes rule |
| `unsafe` | Pointer code | Same, following C#'s contract model |

Library types, not keywords: `Gc<T>`, `Shared<T>`, `Pool<T>`, `Arena`, `Lease<T>`, `Utf8String`, `Result<T, E>`. Rejected along the way: a `my` declaration marker (redundant once ownership comes from types) and Beef-style `scope:label` (covered by `using` allocator scopes).

### Type kinds

- **`class`**: a uniquely owned heap object. It is move-only and never copied implicitly.
- **`struct`**: copyable when it holds no owned fields; move-only when it does.
- **`ref struct`**: a scoped value that may hold borrows (views, iterators, readers).

### Moves are explicit

Moving out of a named variable always says `move`. Implicit moves happen only where the source can never be used again: returns and temporaries. This is the lesson of C++'s `auto_ptr`, whose moves looked like copies and left the source null at runtime; `unique_ptr` fixed it by forbidding copies and requiring an explicit `std::move`.

```csharp
var b = a;              // error: Buffer is move-only. Use 'move a' or 'a.Clone()'
var b = move a;         // explicit transfer; a is dead
Send(move b);           // passing ownership
return b;               // implicit: b goes out of scope anyway
Send(new Buffer());     // implicit: a temporary has no other owner
```

### Move-only types and generics

Every BCL generic assumes `T` can be copied freely: `List<T>` copies elements when it grows, `Dictionary<K, V>` copies on rehash, LINQ copies values into iterators. An owned type inside such code would get a second owner, the same failure that made `auto_ptr` unusable in STL containers. Annotations cannot change the IL of compiled library code, so the rule is enforced where Keen# code meets it:

- Move-only is part of the type (like Swift's `~Copyable`). Patina's `[Owned]` carries the same fact into plain C#.
- Generic type parameters are copy-assuming unless declared otherwise. Keen# collections declare `[MoveSafe] T` and move elements on growth.
- Passing a move-only type to an unannotated generic is a compile error (a Patina diagnostic in C#).
- An annotation pack marks the few BCL generics that never duplicate `T`, such as `Span<T>` and `ReadOnlySpan<T>` used as borrows.

```csharp
var a = new System.Collections.Generic.List<Buffer>();  // error: Buffer is move-only; List<T> may copy T
var b = new KeenSharp.Collections.List<Buffer>();         // OK: moves elements on growth
var c = new System.Collections.Generic.List<int>();      // OK: int is copyable
```

### The no-lifetimes rule

Borrows are second-class: they can be passed down the call stack and held by `ref struct` locals, but never stored in a field of an owned type or returned from a method. This is C#'s `scoped` rule applied everywhere, and it is what removes lifetime annotations. The cost is that a type cannot hold a borrowed view into another type's memory; it must own a copy, take ownership, or use `Shared<T>`.

### Errors read like C#

Compiler errors name the move and the fix, for example: "`buf` was moved on line 12. Pass `in buf` to borrow it instead." C# developers will trip on assignment-moves at least once, so this message matters more than most.

## Allocation model

Scope decides where `new` gets its memory: the scope that selects an allocator is the scope that bounds every allocation from it, so the fast path and the safe path are the same path.

### Allocation scopes

```csharp
public static class AppPools
{
    public static Pool<Buffer> Buffers = new(capacity: 256, size: 4096);   // lives for the whole app
}

public class Router
{
    using new Pool<Buffer>(capacity: 64, size: 4096);   // class-scoped: owned by each Router
    Buffer pending;

    public void Pump(Socket socket)
    {
        var a = new Buffer();                  // from Router's pool
        {
            using new Arena(16 * 1024);        // block-scoped: freed at the closing brace
            var h = new Header();              // from the arena
            var b = new Buffer();              // still Router's pool: a typed match beats a catch-all
        }
        var c = new(AppPools.Buffers) Buffer(); // from an allocator this scope does not own
        pending = move c;                      // fine: AppPools.Buffers outlives the Router
        var d = new(heap) Buffer();            // explicit override
    }
}
```

- **`using new Allocator(...)`** means this scope owns the allocator, routes `new` through it, and frees it at the end. A C# reader's existing meaning ("disposed at scope end") stays accurate.
- **`new(x) T()`** allocates from an allocator the scope does not own. Allocations from it are bounded by that allocator's lifetime, not the block. It lowers to `x.New()` with the constructor run on the result.
- `using` on something the scope does not own (a static, a field, an `in` parameter) is an error with a quick fix to `new(x) T()`.

### Named and unnamed allocators

An unnamed `using new Allocator(...)` changes where `new` gets its memory for the rest of its scope (the block below it, or the whole class) and is freed when the scope ends. That is the normal form. A name is added only to talk to the allocator itself.

```csharp
public class Renderer
{
    using new Pool<Vertex>(capacity: 4096);    // unnamed: just routes new Vertex()
    using Arena scratch = new(1 << 20);        // named: reset every frame

    void RenderFrame()
    {
        var v = new Vertex();                  // from the pool
        var cmd = new DrawCmd();               // from scratch (catch-all)
        Submit(move cmd);
        scratch.Reset();                       // error if anything from scratch is still alive
    }
}
```

Reasons to name an allocator:

- Reset an arena (`scratch.Reset()`); the checker ensures nothing allocated from it is still alive.
- Pass it to code that allocates, as a parameter used with `new(alloc) T()`.
- Pick between two allocators of the same type: `new(large) Buffer()`.
- Inspect or tune it: `pool.InUse`, `pool.Trim()`.

Two allocators serving the same type in one scope:

| Declarations | Result |
| --- | --- |
| Two unnamed | Error at the declaration: the second can never be selected; name one |
| One unnamed, one named | Error at the declaration, for the same reason |
| Two named | Plain `new T()` is an error at the use site; write `new(name) T()` or mark one `using default` |
| Different types (`Pool<Buffer>`, `Pool<Header>`) | No conflict: each serves its own type |
| Typed pool plus catch-all `Arena` | No conflict: the typed pool wins for its type |

At class scope, field order never decides which allocator serves `new`. In a block, a later declaration takes over for the code below it, the same way a variable shadows another.

### Resolution order for `new T(...)`

1. An explicit allocator on the expression: `new(x) T()`.
2. The innermost block-scoped `using` allocator that serves `T`.
3. A class-scoped `using` allocator.
4. The assembly default: `[assembly: DefaultAllocator<T>]`.
5. The built-in default: a general-purpose heap (mimalloc), or the stack when escape analysis proves the value never leaves the frame.

At each level a typed allocator (`Pool<Buffer>`) beats a catch-all (`Arena`). The IDE hover on `new` names the allocator that served it.

### Lifetime rules

| Served by | Allocation may live until |
| --- | --- |
| Block `using` allocator | The end of that block |
| Class `using` allocator | The instance is dropped; returning it to an outside caller is an error |
| `new(x)` with an allocator owned elsewhere | That allocator is dropped |
| Heap | Its owner drops it |

Allocators are dropped in reverse declaration order, after the values allocated from them, so a pool can never be freed while leases are out.

### Allocator kinds

The default heap tier is built on .NET's `NativeMemory` (`Alloc`, `AlignedAlloc`, `Realloc`, `Free`), a thin wrapper over the C runtime's malloc. .NET has no allocator abstraction, arenas, pools or allocation tracking over native memory; Patina.Runtime's allocators and the `IAllocator` interface are the layer Keen# adds on top, with mimalloc as an optional backend. Native buffers reach `Memory<T>`-based APIs through a custom `MemoryManager<T>`.

| Kind | Allocate | Free | Best for |
| --- | --- | --- | --- |
| Stack (compiler-chosen) | Stack pointer move | At frame exit | Small values that never escape |
| Heap (default) | malloc-style | Individually, on drop | Independent, long-lived owners |
| Arena | Pointer bump | All at once, on arena drop | Many values that die together: a request, a frame, a parse |
| Pool | Pop a free slot | Return slot on drop | One type, reused constantly, independent lifetimes |

For a pool, `new T(args)` rents a slot and runs the constructor on it; drop runs the destructor and returns the slot. A constant size that cannot fit a slot is a compile error.

## Lowering to IL

Keen# does not fork Roslyn. It follows Razor's design: translate `.keen` source into C#, let stock Roslyn bind and emit, and map everything back to the original source with `#line` directives.

### Compiler pipeline

1. **Desugar** the new forms into marker C# with a token-level pass over Roslyn's lexer:
   - `Enqueue(move frame)` → `Enqueue(__Move(frame))`
   - `using new Pool<Buffer>();` → `using var __a0 = __Alloc(new Pool<Buffer>());`
   - `gc { ... }` → a block marked for the verifier
2. **Bind** with stock Roslyn, which yields a full semantic model.
3. **Check ownership** with Patina's analysis, which already runs on the Roslyn semantic model; the markers tell it what `move`, `take` and allocator scopes mean, and its rules become errors.
4. **Lower** with a `CSharpSyntaxRewriter`: owned classes to struct handles, `new` to the resolved allocator, drops to `try/finally` with drop flags, lambdas to struct closures; markers removed.
5. **Emit** with stock Roslyn: IL, PDBs and optimizations, with `#line` mapping so breakpoints, stack traces and errors point at the `.keen` source.
6. **Verify** the finished assembly has no GC allocations outside `gc { }` blocks (System.Reflection.Metadata or Cecil).

The output is the IL that careful hand-written GC-free C# would produce, so NativeAOT, trimming, profilers and decompilers work unchanged.

### Build and IDE integration

- A `KeenSharp.Sdk` MSBuild SDK (or a NuGet package hooking in before `CoreCompile`) compiles `.keen` to generated C# and passes it to `Csc`. `.cs` and `.keen` files can share a project.
- IDE support uses a language server that keeps a projected C# document behind each `.keen` file and maps completion, hover and diagnostics back, as Razor does. The first version ships command-line builds with good diagnostics.
- A Roslyn fork (parser and binder only, never the emitter) is a fallback if the marker approach limits diagnostics.

### How constructs lower

| Keen# construct | Lowers to | Why it is GC-free |
| --- | --- | --- |
| Owned `class` | Struct handle over a `NativeMemory.Alloc` pointer (like `Box<T>`) | Never emits `newobj` on a reference type |
| Interfaces and generics | Generics constrained to interfaces, over structs | CoreCLR specializes code per struct type argument: no boxing, no virtual calls |
| Dynamic dispatch | Hand-built vtables with C# function pointers (`delegate*`) | No delegate objects |
| Lambdas | Struct closures passed as constrained generics (`TFunc : IFunc<T>`) | No closure or delegate allocation |
| Drop | Compiler-inserted `Dispose` calls at scope exit, including on exceptions | Deterministic, no finalizer |
| Borrows | `in`, `ref`, `scoped`, `Span<T>`, `ReadOnlySpan<T>` | Native CLR concepts, enforced by the runtime type system |
| Strings | Owned UTF-8 string type, borrowed as `ReadOnlySpan<byte>` | `System.String` only at the boundary |
| Errors | `Result<T, E>`; exceptions reserved for panics | Exception objects allocate |

## Zero-GC guarantee

The promise is precise: Keen# code makes zero GC allocations. The process still has a GC, but Keen# never feeds it, so it causes no GC pauses.

### How it is enforced

- **IL verifier** in the compiler rejects `newobj` on reference types, `box`, `newarr` and calls to known-allocating BCL members in Keen# method bodies.
- **Explicit escape hatch**: a `gc { }` block permits allocation where it is unavoidable (calling an object-returning .NET API). It is visible in review and counted by tooling.
- **Runtime check in tests**: `GC.GetAllocatedBytesForCurrentThread()` stays flat across Keen# calls. A test helper asserts it.

### Where the GC can reappear

| Source | Mitigation |
| --- | --- |
| `System.String` | Owned UTF-8 strings; convert only at the boundary |
| Exceptions | `Result<T, E>`; exceptions only for panics |
| `async` state machines that suspend | Pooled `IValueTaskSource`; otherwise inside `gc { }` |
| .NET APIs returning objects | Wrap in `gc { }` or prefer span-based overloads |

### NoGC package convention

A GC-free library carries a marker the verifier enforces, so the label is a guarantee rather than a claim. The name follows D's `@nogc`, which makes the same promise.

- **Assembly attribute** `[assembly: NoGC]`, checked at build time by the IL verifier. A `NoGC` assembly may contain no GC allocations outside `[AllowGC]` members.
- **Package suffix** `.NoGC` (for example `Iciclecreek.Json.NoGC`) and NuGet tag `nogc`, so the ecosystem is searchable.
- **NoNet** is the informal name for the ecosystem ("C#, without a net"), not the technical marker. It is avoided as a suffix because it can be misread as "no .NET".
- The marker applies to Keen# assemblies and to hand-written C# that passes Patina strict mode (`PatinaStrict`) plus the verifier. In C#, `[AllowGC]` on a member or type stands in for a `gc { }` block.

## .NET interop and boundary rules

Keen# can lend its memory to any .NET API whose signature guarantees it will not keep the reference, and treats every other API as one that might.

### Calling .NET from Keen#

| Parameter shape | Rule | Example |
| --- | --- | --- |
| `Span<T>`, `ReadOnlySpan<T>`, `ref`, `in`, `scoped` | Borrow, allowed with no annotation: the CLR forbids storing these | `stream.Read(buf.AsSpan())` |
| `ref struct` return or local | Scoped value, cannot escape the scope | `new Utf8JsonReader(buf.AsReadOnlySpan())` |
| `Memory<T>`, arrays, object references | Treated as an escape: compile error unless moved, copied or annotated | `list.Add(item)` |
| `Memory<T>` awaited directly | Borrow that lasts until the await completes; storing the `Task` is an error | `await stream.ReadAsync(buf.AsMemory())` |

### Annotation packs

Unannotated APIs default to "may retain". Annotation packs mark non-retaining BCL parameters with Patina's `[Borrowed]`, so calls such as `List<T>.Contains` or `string.Join` need no ceremony. This follows the nullable reference types rollout: the ecosystem gets annotated, not rewritten.

### Holding GC objects: `Gc<T>`

The GC cannot see into native memory, so a GC reference stored inside an owned Keen# object must be held through `Gc<T>`, an owned root handle. Ownership governs the root's lifetime; the GC still governs the object's memory.

```csharp
gc { var fs = File.OpenRead(path); }   // returns Gc<FileStream>: owned; allocation is explicit
Parse(in fs);                           // borrow like any owned value
// scope ends: fs.Dispose() runs, then the root is released
```

- `Gc<T>` wraps a `GCHandle` or a slot in a managed handle table. Dropping it releases the root; the GC reclaims the object later.
- If `T` is `IDisposable`, drop calls `Dispose()` first. This gives compile-time-enforced disposal for ordinary .NET objects: no forgotten `using`, no double dispose.
- `Gc<T>` moves and borrows like any owned value.
- GC references in plain locals and parameters need no wrapper, because the JIT tracks stack roots. Storing a reference type in an owned field or collection without `Gc<T>` is a compile error.

### Shipping Keen# libraries to C#

- A Keen# assembly is a normal NuGet package. C# callers see ordinary types.
- Owned types surface as `IDisposable`, with a finalizer fallback in the style of `SafeHandle` so a leaked handle is eventually freed, not corrupted.
- Patina's `[Owned]` and `[Borrowed]` attributes are emitted into metadata, so C# consumers running Patina get the same checks at the call site.
- APIs prefer callbacks for borrows (`lib.WithBuffer(span => ...)`) over returning borrowed references.
- Debug builds include a leak tracker that reports undisposed owned handles.

## Relationship to Patina and the C# unsafe model

Patina is Keen#'s analysis engine and its on-ramp: the same ownership rules run as warnings in plain C# and as errors in Keen#.

|  | Patina (C#) | Keen# |
| --- | --- | --- |
| Ownership rules | Roslyn analyzer warnings | Compiler errors |
| Annotations | `[Owned]`, `[Owns]`, `[Borrowed]` attributes | Keywords (`m``ove, take`, `in`, `ref`), attributes emitted to metadata |
| Memory | GC plus pooled buffers (Patina.Runtime, CommunityToolkit.HighPerformance) | Native memory only, zero GC allocations |
| Adoption | Any existing C# project | New assemblies or hot paths |

The migration path is: turn on Patina in C#, learn the rules as warnings, then move hot paths into a Keen# assembly where they become errors. Rust offers no gradual path like this.

Under the new C# `unsafe` model, owned Keen# types are "suppress" boundaries: `unsafe` inside, a safe signature outside. Microsoft's model discharges the obligation with runtime guards or documented invariants. Keen# discharges it with the borrow checker, which makes it the proof step for that model.

## Standard library and LINQ-style iterators

LINQ survives intact as lazy struct adapters, and with monomorphized generics and struct closures a chain compiles to one loop with no allocations.

### Borrow or consume

Every collection has two entry points, like Rust's `iter()` and `into_iter()`:

```csharp
var total = orders.Where(o => o.Paid).Sum(o => o.Amount);  // borrows orders; scoped chain
var q = (move orders).Where(o => o.Paid);                   // owns orders; can be returned
```

Borrowing chains are `ref struct` values, so their lambdas can capture locals by reference. That covers most real use: filter, project, aggregate, then `ToList()`.

### Operator support

| Operators | Status |
| --- | --- |
| `Where`, `Select`, `Take`, `Skip`, `Zip`, `SelectMany` | Lazy adapters, no allocation |
| `OrderBy`, `GroupBy`, `Distinct`, `ToDictionary`, `ToList` | Allocate from native memory, return owned results |
| Query syntax (`from ... select`) | Sugar over the same methods |
| `yield` iterators | Lowered to scoped state-machine structs |
| `Select` returning references | Allowed only in scoped chains |
| `IQueryable` and expression trees | Out of scope; replaced later by compile-time generators |

### Core library, first version

- Owned collections: `List<T>`, `Dictionary<K, V>`, `HashSet<T>`, ring buffer.
- Owned UTF-8 `String` and a `StringBuilder`, with formatting into spans.
- `Buffer` and pooled allocators (arena, bump, pool), selectable per scope.
- Span-based I/O wrappers and a JSON reader and writer over `Utf8JsonReader` and `Utf8JsonWriter`.

## Milestones

The first spike adds no new syntax: it proves the zero-GC claim on a real workload using Patina and plain C#.

1. **Spike: plain C# with Patina and Patina.Runtime.**
   - Patina strict mode turns ownership warnings into errors, including: values from an allocator cannot outlive it, pool leases must be returned or moved.
   - Explicit allocators: `using var pool = new Pool<Buffer>(...); var buf = pool.New();`. Add a bump arena to Patina.Runtime if it lacks one.
   - Optional generator: `[Allocator<Pool<Buffer>>(Capacity = 64, Size = 4096)]` on a partial class emits the pool field, helpers and correctly ordered Dispose.
   - An IL check rejects `newobj` of reference types, `box` and `newarr`.
   - One real workload (the XTerm.NET cell buffer or a tokenizer) is rewritten under these rules.
   - Exit: a benchmark shows flat GC allocation counts and equal or better throughput, and a list of the friction that only a compiler fixes (moves vs `using`, struct copies, `unsafe` boilerplate, helper calls).
2. **Desugaring front end and lowering.**
   - Token-level desugaring of `move`, `take`, `gc` and bare `using new`.
   - Owned `class` lowering, drop flags, `new` resolution by scope.
   - Exit: the spike workload compiles from `.keen` source with no hand-written `Dispose` calls.
3. **Core library.**
   - Owned collections, UTF-8 strings, struct closures and LINQ-style iterators over Patina.Runtime allocators.
   - Exit: a JSON parse-and-transform sample runs with zero GC allocations.
4. **Interop.**
   - BCL annotation pack, `[Owned]`/`[Borrowed]` metadata emission, `IDisposable` surfaces for C# callers, `Gc<T>`.
   - Exit: a Keen# library ships to NuGet and is used from a C# app with Patina enabled.
5. **Tooling and NativeAOT.**
   - `KeenSharp.Sdk`, `keensharp` CLI, language server with projected C# documents, NativeAOT publish.
   - Exit: the JSON sample publishes as a small native binary with fast startup.
6. **Later.** Native backend with a C ABI, `async` without allocation, compile-time query generators.

## Open questions

- [ ] Is the no-stored-borrows rule too strict for real code, or is an opt-in lifetime form needed later?
- [ ] How do inheritance and virtual destructors interact with moves and drops?
- [ ] What is the right story for `async`: pooled value tasks, `gc { }` blocks, or structured concurrency only?
- [ ] Is `move` required at every by-value call site, or only a warning when omitted?
- [ ] When a non-constant size cannot fit a pool slot: fall back to the heap with a diagnostic, or fail?
- [ ] Should a method be able to opt in to its caller's allocator (`uses allocator`), or is passing allocators explicitly enough?
- [ ] How much of the BCL needs annotating before Keen# feels usable?
- [ ] How do Keen# assemblies interact with C#'s new `unsafe` model property?

## Naming

GC-free libraries carry `[assembly: NoGC]` and the `.NoGC` package suffix; "NoNet" is the informal name for the ecosystem.

**Keen#** (KeenSharp when spelled out; "Keen" in conversation) is the name. Keen means sharp, which places it in the C# family, and eager, which suits a language people should want to try. It is short, easy to say, and no programming language uses it.

| Identifier | Value |
| --- | --- |
| Namespace | `KeenSharp` |
| Libraries and NuGet IDs | `KeenSharp.*` (for example `KeenSharp.Sdk`) |
| GitHub org, repo and CLI | `keensharp` |
| File extension | `.keen` |

Plain `keen` is avoided as an identifier: the Keen.io analytics company owns the `keen` GitHub org and the `Keen.NET` NuGet package, and a Keen Code CLI agent exists. Earlier working names were CrustSharp and ScopeSharp.

GC-free libraries carry `[assembly: NoGC]` and the `.NoGC` package suffix; "NoNet" is the informal name for the ecosystem.

Taglines: "C# without the garbage.", "Write C#. Ship GC-free.", "Scope decides." and "Where you declare it is how long it lives."
