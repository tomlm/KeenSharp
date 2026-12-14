# Keen# design doc

Dec 13, 2026 · @Tom Laird-McConnell

## Summary

**Keen#: memory-efficient code without the memory management.** C# without the garbage.

Keen# code looks like ordinary C#, and that is the feature: `new`, `var`, classes and lambdas read the same, but they compile to code that reuses memory instead of churning it, with **ownership and lifetimes checked by the compiler**.

Today the readable version of a C# hot path and the memory-efficient version are two different programs, one clean and allocating, the other full of pools, `try/finally`, guards and hand-written loops. Keen# makes them the same program.

The whole surface is C# plus `move`, `take` and `new(x)`: two keywords, and one allocation form that names its allocator. Nothing is implicit except drops: `new T()` is the GC heap, as in C#, and `new(pool) T()` comes from `pool`. There are no modes, levels or escape hatches: GC allocation is allowed anywhere, exactly as in C#.

The core value is three things the compiler does for you:

1. **Ownership checking.** Every pooled buffer, owned object and resource is returned exactly once, never used after return, and never silently given a second owner.
2. **Bookkeeping written by the compiler.** Drops, drop flags, `try/finally` and struct closures are generated, not hand-written.
3. **Explicit allocation, written once.** `new(arena) Node(...)` and `new(pool) byte[n]` take memory from an arena or a pool, and the compiler writes the return, so the fast path and the safe path are the same path.

Under the hood, memory is owned, borrowed and dropped under Rust-style rules, with scopes standing in for lifetime annotations. By default it sits on existing, battle-tested .NET pools; native memory is one line away (`new NativeArena()` instead of `new Arena()`), chosen where the allocator is created, not by a language mode. The output is an ordinary .NET assembly, so any C# project can reference it as a NuGet package and teams adopt it one hot path at a time.

"Garbage" in the tagline means waste of every kind: needless allocations, leaked buffers and the bookkeeping code that guards against them, not only garbage collection.

### Goals

- **Feels like C#.** C# syntax, parsed by Roslyn, with classes, properties, generics, LINQ-style chains and `using`.
- **Memory-efficient by default.** Near-zero allocations in steady state, through arenas and pools named at each allocation, measurable in tests and checkable with an optional analyzer.
- **Compile-time resource safety**: no leaked leases, double returns, use after return or accidental second owners.
- **No lifetime annotations.** Borrows are scoped and never stored, so `'a` never appears.
- **Built on proven pools.** `ArrayPool<T>`, `MemoryPool<T>`, CommunityToolkit and Patina.Runtime pools are the default backings; no custom memory manager is required.
- **Native memory when wanted.** Native pools and arenas (optional `KeenSharp.Native`) take hot paths off the GC heap entirely, safely, with a one-line change at the allocation site.
- **Drop-in .NET interop.** Keen# consumes span-based .NET APIs directly and ships libraries C# can call.

### Non-goals

- Replacing C#, or running existing C# code unchanged.
- Removing the GC from the process. The runtime keeps its GC; Keen# just stops churning it.
- Writing a general-purpose native memory manager in the first version. Native allocators are an optional, later package.
- A native backend or C ABI in the first version. That comes after the language settles.
- Matching Rust's full expressiveness (stored references, lifetime-generic types).
- Data-race freedom (Rust's `Send` / `Sync`) in v1. Owned values can be moved into tasks, but thread safety is not checked.

## Example: memory-efficient C# vs Keen#

Both versions below route frames from a socket into pooled buffers with no steady-state allocations. The C# version carries its correctness in bookkeeping; the Keen# version carries it in the type system.

**Idiomatic memory-efficient C#** (no analyzers): `ArrayPool<byte>`, spans, a disposable struct and a pre-sized queue. After warm-up it allocates nothing.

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
public struct Frame
{
    byte[] data;                               // owned; returns to the pool that served it
    public Frame(byte[] data) => this.data = move data;   // by-value parameter takes ownership
    public Span<byte> Data => data.AsSpan();
    public int Priority => data[0];
}

public class Router
{
    private Pool<byte> _pool = new(capacity: 64, slotLength: 4096);   // owned; drops with the router
    FrameQueue urgent = new();                 // owns frames moved into it

    public void Pump(Socket socket, int threshold)
    {
        while (true)
        {
            var frame = new Frame(new(_pool) byte[4096]);   // the bytes come from the router's pool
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

A pooled buffer remembers the pool that served it, so dropping it returns the slot to the router's pool wherever the frame ends up. Moving the frame into `urgent` is allowed: a pool's buffer is an owned value and goes wherever ownership goes. The pool is an ordinary owned field, dropped with the router after the queue and the frames still in it.

Gone: the double-return guard, `try/finally`, the manual `frame = default`, the hand-written loop to dodge a closure, and both `Dispose` methods (including draining the queue). Now compile errors: copying `frame` and then using it, passing an owned value without `move`, and returning `frame.Data` out of `Pump`. Patina can catch some of the C# hazards as analyzer warnings; Keen# makes them impossible to compile.

### What only the compiler can do

|  | C# + Patina | Keen# |
| --- | --- | --- |
| Ownership checks | Analyzer warnings (suppressible) | Compiler errors |
| Drop after a conditional move | Manual flags and guards | Drop flags, automatic |
| Prevent copying owned values | Analyzer best effort | Move-only types |
| Pooled, deterministically dropped objects | Hand-written structs and guards | Ordinary `class` syntax |
| Capturing lambdas | Allocate unless hand-rolled | Struct closures automatically |
| `new T()` from an allocator | Helper calls (`NewBuffer()`), a hand-written return on every path | `new(pool) T()`, returned by the compiler-written drop |

## Background and prior art

No shipping language combines C# syntax, compile-time ownership checks and memory-efficient allocation that works with or without the GC. Each neighbor below has one or two of these.

| Project | C#-like syntax | No GC | Compile-time ownership | Notes |
| --- | --- | --- | --- | --- |
| [Beef](https://www.beeflang.org/docs/language-guide/memory/) | Yes | Yes | No | Manual `new`/`delete`, `scope` allocations, custom allocators; leak and use-after-free checks at runtime, in debug builds |
| [bflat / Zero C#](https://flattened.net/) | Yes (real C#) | Yes, with `zerolib` | No | Strips the GC but gives no safety model; most of the BCL is unavailable |
| [Midori M#](https://joeduffyblog.com/2015/12/19/safe-native-code) | Yes | No | Partial | Microsoft Research C# dialect with uniqueness and immutability permissions; never released |
| Unity HPC# / Burst | Yes (subset) | Yes | No | No managed objects, `NativeArray<T>` with explicit `Dispose`; safety checks run in the editor only |
| Swift, Hylo, Mojo | No | Yes | Yes | Ownership with familiar syntax; Hylo avoids lifetime annotations by banning stored references |
| Rust | No | Yes | Yes | The model Keen# borrows from, minus lifetimes |

Zero C# (the bflat fork) was the original inspiration: it showed C# can run without a GC, but leaves you with no safety model and little of the library. Keen# takes a different position: Zero C# removes the GC; Keen# makes memory-efficient code safe and easy, GC or not.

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

Two keywords are new. Everything else is C# syntax with a precise ownership meaning.

| New keyword | Meaning | Example |
| --- | --- | --- |
| `move` | Transfer ownership; the source is dead afterwards | `queue.Enqueue(move frame);` |
| `take` | Move a value out of a field, leaving it empty | `var buf = take _buffer;` |

| C# keyword | In C# | In Keen# |
| --- | --- | --- |
| `using` | Dispose at scope end | The same, and redundant: an owned value drops at scope end anyway |
| `new` | GC allocation | The same: the GC heap. `new(x) T()` and `new(x) T[n]` allocate from the allocator `x` |
| `class` | GC reference type | Uniquely owned, move-only, deterministically dropped (optionally pooled) |
| `struct` | Copied value | Copied if it holds nothing owned, otherwise move-only |
| `ref` / `in` | By-reference parameters | Exclusive / shared borrows |
| `scoped`, `ref struct` | Non-escaping references | Same; the basis of the no-lifetimes rule |
| `unsafe` | Pointer code | Same, following C#'s contract model |

Library types, not keywords: `Gc<T>`, `Shared<T>`, `Arena`, `Pool<T>`, `InstancePool<T>`, `Lease<T>`, `Result<T, E>`. Rejected along the way: a `my` declaration marker (redundant once ownership comes from types), Beef-style `scope:label` (covered by an arena local and `new(arena)`), a `gc { }` block (it existed only as an escape hatch for an allocation verifier, and allocation checking is now optional tooling, not part of the language), `with (allocator) { }` (covered by `new(x)`, and it clashes with C#'s `with` expressions), scope-routed `using new` (action at a distance: the same `new` meant different things depending on a line you might not see, which also needed a resolution order, named and unnamed allocator rules and class-scoped allocators), and `uses allocator` (a hidden parameter; an explicit allocator parameter says the same thing).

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

Compiler errors name the move and the fix, for example: "`buf` was moved on line 12. Pass `in buf` to borrow it instead." C# developers will trip on the move rules at least once, so these messages matter more than most.

## Ownership patterns

The classic Rust ownership patterns are Keen#'s conformance suite. `docs/patterns.md` writes each one in Rust, C# + Patina and Keen#. The decisions below close the gaps that comparison exposed.

### Aliasing XOR mutability

While a shared borrow of an owned value is alive, the value cannot be mutated or exclusively borrowed; while an exclusive (`ref`) borrow is alive, no other borrow can exist. This is the rule behind Rust's iterator-invalidation guarantee.

```csharp
var first = v.AsSpan()[0..1];
v.Add(4);                     // error: 'v' is borrowed by 'first'
Use(first);

foreach (var x in v)
    if (x > 2) v.Add(0);      // error: 'v' is borrowed by this foreach
```

The rule applies to owned values in Keen# code. Shared classes (below) behave like ordinary C# objects and keep .NET's runtime checks, such as "collection was modified".

### Borrows end at last use

Borrows use non-lexical lifetimes: a borrow ends at its last use, not at the end of the scope. Drops still happen at scope end. Rust's move to this model in 2018 is the main reason its borrow checker stopped rejecting natural code.

```csharp
var first = v[0];             // borrow, last used on the next line
v.Add(first);                 // OK
```

### Disjoint borrows

Distinct fields can be borrowed exclusively at the same time; the same field cannot. Spans are split into non-overlapping exclusive borrows with `SplitAt`.

```csharp
Fill(ref this.x, ref this.y);       // OK: disjoint fields
var (left, right) = buf.SplitAt(mid);
```

### Shared ownership uses the GC

Cyclic and shared structures (trees with parent links, graphs, doubly linked lists, observer lists) do not need `Rc`, `Weak` or `RefCell`. A `shared class` (exact syntax open) opts a type out of single ownership: it behaves exactly like a normal C# class, and the GC handles cycles. Shared mutable state lives in shared classes; owned types are mutated through exclusive borrows.

`Shared<T>` is reserved for reference-counted handles to native-backed values.

### Consuming methods

An instance method borrows `this` by default. A method marked `[Consuming]` (Patina's attribute) takes ownership of its receiver instead: at the call site the receiver is moved, and using it afterwards is an error. This is Rust's `self` and Swift's `consuming`, and it suits terminal operations such as `Build()`, `Complete()` and `Close()`, and typestate transitions.

```csharp
public class RequestBuilder
{
    public RequestBuilder Url(string url) { _url = url; return this; }      // returns this: ownership passes through
    public RequestBuilder Body(int length) { _body = Lease<byte>.Rent(length); return this; }
    [Consuming] public Request Build() => new Request(_url, take _body, _headers);
}

var req = new RequestBuilder().Url(u).Body(10).Build();   // OK: the temporary flows through the chain into Build
b.Build();
b.Url(v);                                                 // error: 'b' was consumed by 'Build()'
```

**Methods that return `this` pass ownership through.** A method whose every return is `return this` (Patina's `[return: This]`; Keen# infers it, so it is written only on abstract and interface methods) returns its receiver with whatever ownership the receiver had. Called on an owned temporary, the result is that owned value, which is how `new RequestBuilder().Url(u).Build()` hands the builder to `Build`. Called on a variable or a borrow, the result is a borrow of the same object, not a second owner, so `b.Url(u);` on its own line is fine and leaves `b` owning the builder.

That is why the fluent methods carry no attribute. Marking them `[Consuming]` would be a trap: `b.Url("x");` as a statement would move `b` into the call and then drop the discarded result, destroying the builder the caller still meant to use.

**Why not `move this`.** An earlier draft declared consuming methods as `Build(move this)`. `move` is an action at a call site: it says "the value leaves here". In a declaration it would describe what the method does to its caller instead, a different meaning for the same keyword. An attribute on the method says it directly, matches Swift's `consuming` modifier, and is the same annotation C# + Patina uses, so a Keen# library and its C# callers read alike.

## Allocation model

Every allocation says where its memory comes from. `new T(...)` and `new T[n]` mean exactly what they mean in C#: the GC heap (or the stack, when the JIT's escape analysis proves a value never leaves the frame). `new(x) T(...)` and `new(x) T[n]` allocate from the allocator `x`. Nothing routes a plain `new` anywhere else; the only implicit thing is drops.

### Allocators

An allocator is an ordinary owned value. It is created with `new` like anything else, held in a local or a field, and dropped at the end of its scope like any owned value, which frees its memory. `using var` still compiles but is redundant. An allocator in a field drops with its owner, after the other owned fields (which may hold what came from it).

```csharp
public static class AppPools
{
    public static Pool<byte> Bodies = new(capacity: 256, slotLength: 4096);   // lives for the whole app
}

public class Router
{
    private Pool<byte> _pool = new(capacity: 64, slotLength: 4096);   // owned by each Router; drops with it
    Buffer pending;

    public void Pump(Socket socket)
    {
        var frame = new(_pool) byte[4096];                 // from the router's pool
        {
            var arena = new Arena(16 * 1024);              // freed at the closing brace
            var header = new(arena) Header(frame);         // from the arena
            var copy = new Header(frame);                  // the GC heap, as in C#
        }
        pending = new Buffer(new(AppPools.Bodies) byte[64]);   // fine: AppPools.Bodies outlives the Router
    }
}
```

Users choose between two kinds of allocator:

| | Arena | Pool |
| --- | --- | --- |
| Freed when | All at once: at `Reset()`, or when the arena drops | One object or buffer at a time, when its owner drops it |
| Ownership | Objects are shared freely inside the arena; no moves, no drops of their own | Each object or buffer is owned and move-checked, like any owned value |
| Can it leave its scope | No: its objects can't outlive the arena's region (PAT032, PAT035) | Yes: anywhere ownership can go (a queue, another method, another thread) |
| `.Shared` | No (see below) | `InstancePool<T>.Shared`, thread-safe; buffers of any size from `Lease<T>.Rent(n)` |
| Classes with real cleanup | Not allowed (an arena runs no drops; KEEN010) | Allowed: the drop runs the cleanup, then returns the object |
| Good for | Many values that die together: a request, a frame, a parse, a tree | Objects or buffers with independent lifetimes, reused constantly |

The user-facing types:

| Type | Kind | Backing | Serves |
| --- | --- | --- | --- |
| `Arena` | Arena | Managed | Unmanaged values (`new(arena) int[n]` is a span), and objects of any number of `.ks` classes |
| `NativeArena` | Arena | Native (`KeenSharp.Native`) | Unmanaged values, and `.ks` classes as structs in native memory |
| `Pool<T>` | Pool | Managed (`ArrayPool<T>`) | Fixed-length buffers: `new(pool) T[n]` |
| `NativePool<T>` | Pool | Native | Fixed-length buffers |
| `InstancePool<T>` | Pool | Managed | Objects of one `.ks` class: `new(pool) C(...)`; `InstancePool<T>.Shared` is the process-wide, thread-safe one |
| `Lease<T>.Rent(n)` | Pool | Managed (`ArrayPool<T>.Shared`) | A buffer of any length, as an owned lease |
| `NativeHeap` | Heap | Native | Raw blocks, freed one at a time (`Allocator.New`/`Drop`); no `.ks` classes |

`InstancePool<T>` is named to avoid `Microsoft.Extensions.ObjectPool.ObjectPool<T>`. `new(pool) C(args)` takes a returned object (or a new one) and runs the constructor on it, resetting the fields the constructor doesn't set, as an arena does. `InstancePool<T>.Shared` is designed like `ArrayPool<T>.Shared`: a few objects per thread, then a bounded store behind a lock, so `new(InstancePool<Message>.Shared) Message(...)` works anywhere and an object may be dropped on another thread. A pool keeps a bounded number of returned objects; one returned to a full or dropped pool goes to the GC, so an object outliving its pool is harmless.

**No shared arena.** There is no `Arena.Shared`, by design. An arena that never drops never frees anything: every reset would have to be global, and the escape check needs a region that ends. A process-wide pool works because each of its objects is freed on its own.

**Allocators pass as generic struct parameters.** A method that allocates takes its allocator as a parameter: `ref TArena arena` where `TArena : struct, IArena`, or `IBufferPool<T>`, `IInstancePool<T>` for pools. Every allocator type is a struct, so CoreCLR and NativeAOT compile the method once per allocator type, with no interface dispatch or boxing, and the same `.ks` code runs on a managed or a native arena. The caller chooses:

```csharp
static TreeNode BottomUpTree<TArena>(ref TArena arena, int depth) where TArena : struct, IArena
    => depth > 0
        ? new(arena) TreeNode(BottomUpTree(ref arena, depth - 1), BottomUpTree(ref arena, depth - 1))
        : new(arena) TreeNode(null, null);

var arena = new Arena();                          // or new NativeArena(): nothing else changes
var tree = TreeNode.BottomUpTree(ref arena, 10);
```

The result of a method like this belongs to its caller's arena: the compiler marks it `[return: RegionOf(nameof(arena))]`, and Patina checks the caller.

**Spans from a pool are returned at the end of the block.** `Span<byte> buf = new(pool) byte[n];` takes a buffer from the pool and keeps a hidden owner for it; the compiler returns the buffer at the end of the block, on every path out of it, exceptions included. The span can't be returned or stored. From an arena, `Span<int> s = new(arena) int[n];` is freed with the arena.

**Arena reuse in loops.** An arena declared at the top of a loop body (`var arena = new Arena();`) frees each iteration's objects at the end of the iteration. When the body only allocates from it, calls methods on it and passes it by `ref`, the compiler hoists it out of the loop and resets it at the end of every iteration instead: the same meaning, without creating an arena per pass. A hand-written `arena.Reset()` works too, and the escape check treats it like the end of the region.

**Why `ObjectArena` is internal.** The CLR can't place a managed object in an arena's raw bytes (only the GC allocates objects, and it must see their references), so a managed arena serves classes by recycling instances, one list per class beside its byte chunks. `Arena` hides that: one arena serves objects of any number of classes plus unmanaged values, all freed by one `Reset()`, as a mixed object graph like a JSON tree needs.

The interfaces, all in `KeenSharp.Core`: `IArena` (`New<T>`, `NewArray<T>`, `NewObject<T>`, `Reset`, `Generation`; `Arena`, `NativeArena`), `IBufferPool<T>` (`Rent(n, out token)`, `Return(token)`; `Pool<T>`, `NativePool<T>`) and `IInstancePool<T>` (`NewObject()`; `InstancePool<T>`). The native library keeps `IAllocator` for raw blocks.

### Lifetime rules

| Allocated from | It may live until |
| --- | --- |
| An arena local | The end of the arena's block, or the arena's next `Reset()` |
| An arena parameter | The caller's arena region (the caller's block, or its next `Reset()`) |
| An arena field | The owning instance drops; returning it to an outside caller is an error |
| A pool | Its owner drops it, wherever it went |
| The heap | Its owner drops it |

Locals drop in reverse declaration order, so an allocator declared before what came from it drops after it; a pool disposed with leases out throws in debug builds, and Patina reports a value outliving its pool (PAT025).

#### Arena objects and their regions

An object allocated from an arena is a scoped value of that arena's region, under the no-lifetimes rule: it is checked against its region, and nothing is written about lifetimes. Arena objects can be shared freely, but they can't leave their arena.

- **Regions.** An object's region is the scope of the arena variable named in `new(arena)`: a local's block, an arena parameter's caller region (which outlives the whole call), or for an arena field, the lifetime of the instance. Regions nest lexically, so an inner region ends before an outer one. A `Reset()` ends the region early for everything allocated before it.
- **Sharing.** An arena never runs drops (KEEN010 keeps classes with real cleanup out of arenas), so aliasing can't double-free or leak. Inside its region an arena object can be copied, aliased and linked from several places; `move` is allowed but not required, and a use after `move` isn't an error for it. Its only rule is that it can't outlive its region.
- **Allowed:** using it anywhere inside its region; storing it in a field of an object from the same region or an inner one (inner may point to outer, never outer to inner); passing it to a parameter that doesn't escape; returning it from a method that allocated it from an arena parameter (the result belongs to the caller's arena), or returning an object derived from a parameter (its region is that argument's); capturing it in a lambda passed to a non-escaping delegate parameter (`Parallel.For`, `Parallel.ForEach`, `Parallel.Invoke`, or a lambda invoked locally); and, in an async method, awaiting inside the arena's own block.
- **Errors**, each naming the arena by its line: storing it in a static, in a field of a GC heap or owned object that may outlive the region, or in an object from an outer region; returning it past its region; passing it to a parameter that may keep it; capturing it in a lambda that may escape (`Task.Run`, `Task.Factory.StartNew`, `new Thread`, an event, a delegate stored in a field, an unannotated delegate parameter); using it after its arena's `Reset()` (PAT035); and, in an async method, using an arena object that came from a parameter after an `await`, since the caller may reset its arena while the method is suspended.

```csharp
void Build(int depth)
{
    var arena = new Arena();                                                 // line 3
    var tree = TreeNode.BottomUpTree(ref arena, depth);
    Parallel.For(0, 4, i => Check(tree));                                    // OK: Parallel.For returns after its body does
    Task.Run(() => Check(tree));                                             // error: 'tree' belongs to the arena 'arena' declared on line 3 and can't be captured by a task that outlives it
    Task.Run(() => { var own = new Arena(); Check(TreeNode.BottomUpTree(ref own, depth)); });   // OK: the task has its own arena
    s_cache = new TreeNode(null, null);                                      // OK: a heap object
    arena.Reset();
    Check(tree);                                                             // error: 'tree' is used after 'arena.Reset()' freed it
}
```

**Parameters are inferred.** A class-typed parameter doesn't escape when the method never stores it, captures it in an escaping lambda, or keeps it some other way; returning it is allowed and ties the result to the argument's region. The compiler infers this for every method and emits Patina's `[Borrowed]` on parameters that don't escape, and `[StoredIn]` on those kept only in the receiver, in another argument's object, or in an object from an arena parameter (`[StoredIn(nameof(arena))]`), so C# callers and Patina see the same contract. BCL methods come from annotation packs, which mark `Parallel.For`, `Parallel.ForEach` and `Parallel.Invoke` delegate parameters as borrowed. An unannotated external parameter is assumed to escape: passing an arena object to it is an error whose fix is to copy it to the heap with a plain `new`, or to give the task its own arena.

**The check lives in Patina.** Patina's `[ArenaObject]` marks a type whose values live in a region, `[return: RegionOf]` ties a result to the region of its receiver or an argument (an arena's `NewObject<T>()`, a method that allocates from an arena parameter), and `[StoredIn]` says where a parameter may be kept. With those in the lowered C#, Patina checks every rule above (PAT032; PAT033 for the `await` case; PAT035 for use after `Reset()`); the compiler only infers and writes them.

**A debug-only safety net.** Each arena reset or disposal starts a new generation. In Debug builds each arena object records the generation it was created in (a field for the managed `Arena`, a word after the struct for `NativeArena`), and every member access through a reference to one checks it, throwing `StaleArenaObjectException` on a stale access. Release builds have no check and no extra field; `<KeenSharpArenaChecks>false</KeenSharpArenaChecks>` turns it off in Debug too. It catches what the static rule can't see, until the memory is handed out again.

**Pool objects aren't region-bound.** An object from an `InstancePool<T>` is an ordinary owned value: it follows the ownership and move rules, and its drop returns it to its pool.

**Rejected:**

- *Reference counting* arena objects (a count per object, or per arena, that must reach zero when the arena ends): it costs a count update on every copy, which is most of what arena code does, and it only fails when the arena ends, at run time, which is too late to say where the reference escaped.
- *Silent boxing* (copying an object to the heap when it would escape): it changes object identity behind the programmer's back, so two references that looked equal stop being the same object. Copying stays explicit: a plain `new`.

**Planned: structured concurrency.** Tasks started in a block and awaited or waited on in the same block (`Task.WaitAll`, `await Task.WhenAll`) could end their lambdas' borrows when the wait completes, so a `Task.Run` lambda could use the block's arena objects like a `Parallel.For` body. That needs Patina to recognize the wait; until then such lambdas count as escaping.

### Pool backings: managed by default, native optional

The ownership rules and compiler-written drops are the same for every backing; only where the memory lives changes. Swapping backings is a one-line change where the allocator is created.

```csharp
var pool = new Pool<byte>(capacity: 64, slotLength: 4096);         // default: managed (ArrayPool-backed)
var pool = new NativePool<byte>(capacity: 64, slotLength: 4096);   // opt-in: KeenSharp.Native, zero GC
```

**Managed backings are the default**, built on existing, battle-tested .NET pools: `ArrayPool<T>`, `MemoryPool<T>`, CommunityToolkit's `MemoryOwner<T>` and `SpanOwner<T>`, and Patina.Runtime's pooled buffers. Teams already using these get compile-time safety for their existing patterns immediately. v1 contains no custom native memory management.

**Native backings are an optional package** (for example `KeenSharp.Native`), built on .NET's `NativeMemory` (`Alloc`, `AlignedAlloc`, `Realloc`, `Free`), possibly with a mimalloc binding. .NET has no allocator abstraction, arenas or pools over native memory; this package adds them. Keen# makes native memory safe to use, because the checker prevents misuse, but nothing in the language depends on it. Native buffers reach `Memory<T>`-based APIs through a custom `MemoryManager<T>`.

| | Managed pool (GC heap) | Native pool (malloc) |
| --- | --- | --- |
| Access speed via `Span<T>` | Same | Same |
| Rent / return cost | Fast (thread-local caches) | Fast |
| Native I/O and interop | Arrays can move; must be pinned for native calls | Never moves; no pinning |
| Alignment | ~8–16 bytes | Any (cache lines, pages, SIMD) |
| Sizes | Rounded up to powers of two | Exact |
| GC involvement | Lives in gen 2; counted in heap size | None |
| `byte[]` and `Memory<T>` APIs | Work directly | Need a `MemoryManager<T>` wrapper |
| Diagnostics | Visible to .NET memory tools | Needs native profilers |
| Leak, use after return, double return | Prevented by the checker | Prevented by the checker |

For many workloads the throughput difference is small, and the choice is about interop. For allocation-heavy code it is not: in binary-trees, native arenas were about 16–25% faster than the managed backing and used far less peak memory (17 MB against 52 MB at depth 16). That gain comes from choosing the backing, not from a language mode (see "Allocation checking").

## Lowering to IL

Keen# does not fork Roslyn. It follows Razor's design: translate `.ks` source into C#, let stock Roslyn bind and emit, and map everything back to the original source with `#line` directives.

### Compiler pipeline

1. **Desugar** the new forms into marker C# with a token-level pass over Roslyn's lexer:
   - `Enqueue(move frame)` → `Enqueue(__Move(frame))`
   - `new(pool) byte[n]` → `__KeenMarkers.NewIn(pool, new byte[n])`, `new(arena) Node(a)` → `__KeenMarkers.NewObjectIn(arena, new Node(a))`
2. **Bind** with stock Roslyn, which yields a full semantic model.
3. **Check ownership** with Patina's analysis, which already runs on the Roslyn semantic model; the markers tell it what `move`, `take` and `new(x)` mean, and its rules become errors.
4. **Lower** with a `CSharpSyntaxRewriter`: owned classes to ordinary classes with compiler-inserted drops, `new(x)` to a call on the allocator `x`, drops to `try/finally` with drop flags, lambdas to struct closures; markers removed.
5. **Emit** with stock Roslyn: IL, PDBs and optimizations, with `#line` mapping so breakpoints, stack traces and errors point at the `.ks` source.

Allocation checking is not a compiler step; the optional analyzer below runs only when a project opts in.

The output is the IL that careful hand-written pooled C# would produce, so NativeAOT, trimming, profilers and decompilers work unchanged.

### Build and IDE integration

- A `KeenSharp.Sdk` MSBuild SDK (or a NuGet package hooking in before `CoreCompile`) compiles `.ks` to generated C# and passes it to `Csc`. `.cs` and `.ks` files can share a project.
- IDE support uses a language server that keeps a projected C# document behind each `.ks` file and maps completion, hover and diagnostics back, as Razor does. The first version ships command-line builds with good diagnostics.
- A Roslyn fork (parser and binder only, never the emitter) is a fallback if the marker approach limits diagnostics.

### How constructs lower

| Keen# construct | Lowers to | Why it is efficient |
| --- | --- | --- |
| Owned `class` | An ordinary class with compiler-enforced single ownership and deterministic drop; `new(pool) C()` takes a recycled instance from an `InstancePool<C>` and the drop returns it | Reused instead of churned; resources released at a known point |
| Owned `class` from an arena | `new(arena) C()` takes a recycled instance from the arena and runs the constructor on it; no drop | Reused with no per-object bookkeeping; freed all at once |
| Owned `class` from a `NativeArena` | Struct handle over native memory (like `Box<T>`) | Never emits `newobj` on a reference type |
| Span from a pool | `scoped Span<T> s = pool.Rent(n, out var token)`, with `pool.Return(token)` in a `finally` | Returned on every path, with no owner object |
| Arena declared in a loop body | One arena before the loop, `Reset()` at the end of each iteration | No arena setup per pass |
| Interfaces and generics | Generics constrained to interfaces, over structs | CoreCLR specializes code per struct type argument: no boxing, no virtual calls |
| Dynamic dispatch | Hand-built vtables with C# function pointers (`delegate*`) | No delegate objects |
| Lambdas | Struct closures passed as constrained generics (`TFunc : IFunc<T>`) | No closure or delegate allocation |
| Drop | Compiler-inserted `Dispose` calls at scope exit, including on exceptions | Deterministic, no finalizer |
| Borrows | `in`, `ref`, `scoped`, `Span<T>`, `ReadOnlySpan<T>` | Native CLR concepts, enforced by the runtime type system |
| Strings | `System.String`; an `in string` parameter lowers to `ReadOnlySpan<char>` plus an interpolated-string-handler overload | Interpolated arguments to `in string` never create a `string` |
| Errors | `Result<T, E>`; exceptions reserved for panics | Exception objects allocate |

## Allocation checking (optional tooling)

The language doesn't prove code allocation-free, and it has no levels, attributes or escape hatches for it. GC allocations are allowed anywhere, as in C#. What makes Keen# code memory-efficient is ownership plus explicit allocators: `new(x)` reuses memory from an arena or a pool, and the compiler writes the drops that give it back. Proving that a given method never touches the GC heap is a separate concern, served by tooling.

- **`KeenSharp.Analyzers.Allocations`** (optional package, working name) warns about GC-heap allocations in the members and types you mark: `newobj` on a reference type, boxing, `newarr`, closures and delegates it couldn't lower to structs, `foreach` over an interface enumerator, `async` state machines, event subscriptions, and calls to known-allocating BCL members. Allocation through an allocator (`new(x)` from a pool or an arena, managed or native) isn't reported, and neither is `throw new X(...)`: an exception allocates only on a failure path, and flagging every argument check would bury real findings in noise. It is the same kind of tool as Rider's Heap Allocation Viewer or ClrHeapAllocationAnalyzer: it works on hand-written C# as well as Keen#, and it is never needed to compile.
- **Runtime check in tests and benchmarks:** `GC.GetAllocatedBytesForCurrentThread()` stays flat across a call after warm-up. A test helper asserts it, and BenchmarkDotNet's memory diagnoser shows it.

Getting off the GC heap is a choice of backing, not a mode. `new Arena()` creates an arena of managed memory that is reused; `new NativeArena()` (from the optional `KeenSharp.Native`) creates one of native memory, and nothing it hands out is ever seen by the GC. In binary-trees, the native backing was about 16–25% faster than the managed one and much smaller at its peak (17 MB against 52 MB at depth 16). The program is the same apart from that one line, and nothing has to be proven to get the speed. The process always keeps its GC; native-backed code simply doesn't feed it.

A library that is allocation-free can say so in its README and keep the analyzer on in its own build. That is a property of the library and its tests, not a language concept or a package-naming rule.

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

Unannotated APIs default to "may retain". Annotation packs mark non-retaining BCL parameters with Patina's `[Borrowed]`, so calls such as `List<T>.Contains` or `string.Join` need no ceremony. Patina's built-in pack already marks the delegate parameters of `Parallel.For`, `Parallel.ForEach` and `Parallel.Invoke`, so their lambdas can use arena objects. This follows the nullable reference types rollout: the ecosystem gets annotated, not rewritten.

### Holding GC objects: `Gc<T>`

Owned objects on the managed backing are ordinary GC objects, so they can hold GC references directly. Native-backed owned objects are different: the GC cannot see into native memory, so a GC reference stored inside one must be held through `Gc<T>`, an owned root handle. Ownership governs the root's lifetime; the GC still governs the object's memory. `Gc<T>` is also useful on its own, because it gives any `IDisposable` deterministic, compiler-enforced disposal.

```csharp
var fs = new Gc<FileStream>(File.OpenRead(path));   // owned root handle
Parse(in fs);                                        // borrow like any owned value
// scope ends: fs.Dispose() runs, then the root is released
```

- `Gc<T>` wraps a `GCHandle` or a slot in a managed handle table. Dropping it releases the root; the GC reclaims the object later.
- If `T` is `IDisposable`, drop calls `Dispose()` first. This gives compile-time-enforced disposal for ordinary .NET objects: no forgotten `using`, no double dispose.
- `Gc<T>` moves and borrows like any owned value.
- GC references in plain locals and parameters need no wrapper, because the JIT tracks stack roots. Storing a reference type in a field of a native-backed owned type without `Gc<T>` is a compile error.

### Shipping Keen# libraries to C#

- A Keen# assembly is a normal NuGet package. C# callers see ordinary types.
- Owned types surface as `IDisposable`, with a finalizer fallback in the style of `SafeHandle` so a leaked handle is eventually freed, not corrupted.
- Patina's `[Owned]`, `[Borrowed]`, `[Consuming]` and `[return: This]` attributes are emitted into metadata, so C# consumers running Patina get the same checks at the call site: a consumed receiver can't be used again, and a fluent chain on an owned value keeps its single owner.
- APIs prefer callbacks for borrows (`lib.WithBuffer(span => ...)`) over returning borrowed references.
- Debug builds include a leak tracker that reports undisposed owned handles.

### How .NET types fit the ownership model

Keen# has almost no special support for the BCL. Ordinary .NET code keeps its C# meaning, GC allocations included. A few existing .NET concepts already mean ownership or borrowing, and Keen# reads them that way:

- **`IDisposable` is drop.** An owned value whose type implements `IDisposable` has `Dispose()` called when it drops, so streams, sockets and other BCL resources take part in ownership with no wrapper. `using var` still compiles but is redundant, and the compiler can say so.
- **`Span<T>`, `ReadOnlySpan<T>`, `in` and `ref` are borrows**, under the same rules as everywhere else: they can't be stored past the call. C# already enforces most of this through `ref struct`.
- **Arrays are like any other `new`.** `new T[n]` is a GC array, as in C#; `new(pool) T[n]` takes a buffer from a pool, owned and returned when its owner drops it, and `Span<T> s = new(x) T[n]` borrows one for the block.
- **BCL calls are checked through annotations.** The move checker needs to know which methods keep an argument (`list.Add(item)` is a move) and which only read it (a borrow). That comes from annotation packs (see "Annotation packs"), not from special cases in the compiler.

Lambdas lower to struct closures (see "How constructs lower"). Exceptions stay ordinary C#: `throw new X(...)` allocates only on a failure path, and `Result<T, E>` is available for hot error paths.

After v1: mapping `IMemoryOwner<T>` and `Memory<T>` onto owned buffers in both directions, so ArrayPool- and MemoryPool-based libraries interoperate without adapters.

## Relationship to Patina and the C# unsafe model

Patina is Keen#'s analysis engine and its on-ramp: the same ownership rules run as warnings in plain C# and as errors in Keen#.

|  | Patina (C#) | Keen# |
| --- | --- | --- |
| Ownership rules | Roslyn analyzer warnings | Compiler errors |
| Annotations | `[Owned]`, `[Owns]`, `[Borrowed]`, `[Consuming]`, `[return: This]` attributes | Keywords (`move`, `take`, `in`, `ref`), `[Consuming]` on consuming methods, `[return: This]` inferred; attributes emitted to metadata |
| Arena regions | `[ArenaObject]`, `[return: RegionOf]`, `[StoredIn]`, `[Borrowed]`; PAT032 (an arena object leaves its region), PAT033 (a borrowed one used after `await`), PAT035 (one used after its arena's `Reset()`) | Arena classes, results from arena parameters, and `[Borrowed]`/`[StoredIn]` inferred and emitted; the same rules as errors, plus a Debug-only generation check |
| Memory | GC plus pooled buffers (Patina.Runtime, CommunityToolkit.HighPerformance) | The same managed pools by default, with compiler-written drops; native pools and arenas as an opt-in backing |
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
| `OrderBy`, `GroupBy`, `Distinct`, `ToDictionary`, `ToList` | Allocate from an allocator passed in (or the heap), return owned results |
| Query syntax (`from ... select`) | Sugar over the same methods |
| `yield` iterators | Lowered to scoped state-machine structs |
| `Select` returning references | Allowed only in scoped chains |
| `IQueryable` and expression trees | Out of scope; replaced later by compile-time generators |

### Strings: `in string` is a borrow

Strings are plain C# strings. `var s = $"..."` is a `System.String`, exactly as in C#. Keen# adds one thing, and it uses a rule the language already has: an `in` parameter is a borrow, so a method that takes `in string` promises not to keep the text. That promise makes a temporary buffer safe, and it is where most string garbage comes from: log messages, `ToString()` for comparing or writing, and interpolation passed to a method and thrown away.

```csharp
void Log(in string text)                // the callee only reads the text
{
    if (text.StartsWith("ERR")) errors++;
    Out.Write(text);
}

Log("starting");                        // a literal: no allocation
Log(name);                              // an existing string: no allocation
Log($"depth {depth} check {check}");    // formatted into a borrowed buffer: no string is created
```

Keen# lowers `in string` to two overloads, both ordinary C#:

```csharp
void Log(ReadOnlySpan<char> text) { ... }                   // the real body

void Log([InterpolatedStringHandlerArgument] ref BorrowedTextHandler h)
{
    try { Log(h.Text); } finally { h.Dispose(); }            // written by the compiler as a drop
}
```

- A literal or an existing `string` converts to `ReadOnlySpan<char>` for free.
- An interpolated argument uses C# 10's interpolated string handlers. `BorrowedTextHandler` is a `ref struct` that formats each part through `ISpanFormattable` into an inline stack buffer (a C# 12 `[InlineArray]`, around 256 chars), falls back to `ArrayPool<char>` for long text, lends the result to the call and gives the buffer back afterwards. No `string` exists at any point.
- C# callers of a Keen# library see the same two overloads, so they get allocation-free interpolation too.
- By-value `string` parameters are unchanged C#. Only `in string` opts in, so existing code keeps its meaning.

Inside the method, `text` is a `ReadOnlySpan<char>`:

- `Length`, `text[i]`, slicing, `foreach`, and the `MemoryExtensions` API (`IndexOf`, `StartsWith`, `Trim`, `SequenceEqual`, comparisons) work unchanged, as do span-taking BCL APIs such as `int.Parse` and .NET 9's span-based dictionary lookups.
- An API that needs a real `string` takes `text.ToString()`, which makes the allocation visible.
- Borrow rules apply: `text` can't be stored, captured by a lambda or used across an `await`. The error says so in C# terms: "`text` is borrowed; call `.ToString()` to keep a copy."

Output APIs in the core library (`Out`, `Log`) are ordinary methods with `in string` parameters, so printing and logging allocate nothing with no special handler types. The handler is also a scoped, exclusive borrow of its buffer, so the aliasing rules catch re-entrant writes into the same buffer, which hand-written C# handlers with a shared `[ThreadStatic]` buffer silently get wrong.

An owned string type (`KString`) was considered and dropped. Almost every string use is either a borrow (handled above) or needs a real `System.String` for a BCL API. Text that an owned object keeps can be an owned `char` buffer (`Lease<char>`) exposing `AsSpan()`. An owned string type can be added later if real code keeps reaching for one.

### Core library, first version

- Owned collections: `List<T>`, `Dictionary<K, V>`, `HashSet<T>`, ring buffer.
- `in string` borrows with the `BorrowedTextHandler`, and `Out` and `Log` built on them.
- Arenas and pools (`Arena`, `Pool<T>`, `InstancePool<T>`, `Lease<T>`), passed explicitly and named at each `new(x)`.
- Span-based I/O wrappers and a JSON reader and writer over `Utf8JsonReader` and `Utf8JsonWriter`.

## Milestones

v1 risk is compiler work, not allocator work: every milestone through the core library runs on managed pools. The first spike adds no new syntax: it proves the memory-efficiency claim on a real workload using Patina and plain C#.

1. **Spike: plain C# with Patina and Patina.Runtime.**
   - Patina strict mode turns ownership warnings into errors, including: values from an allocator cannot outlive it, pool leases must be returned or moved.
   - Explicit allocators over managed pools (`ArrayPool<T>`, Patina.Runtime): `using var pool = new Pool<Buffer>(...); var buf = pool.New();`. Add a bump arena to Patina.Runtime if it lacks one.
   - Optional generator: `[Allocator<Pool<Buffer>>(Capacity = 64, Size = 4096)]` on a partial class emits the pool field, helpers and correctly ordered Dispose.
   - An IL allocation check flags allocations outside recognized pools. (Done; it has since moved out of the language into the optional `KeenSharp.Analyzers.Allocations`.)
   - One real workload (the XTerm.NET cell buffer or a tokenizer) is rewritten under these rules.
   - Exit: a benchmark shows flat steady-state allocation counts and equal or better throughput, and a list of the friction that only a compiler fixes (moves vs `using`, struct copies, guard boilerplate, helper calls).
2. **Desugaring front end and lowering.**
   - Token-level desugaring of `move`, `take` and `new(x)`.
   - Owned `class` lowering, drop flags, allocation from explicit allocators (arenas, pools) and their compiler-written returns. (Built first with scope routing, `using new` and `uses allocator`; replaced by explicit allocators, see "Allocators".)
   - Exit: the spike workload compiles from `.ks` source with no hand-written `Dispose` calls.
3. **Core library.**
   - Owned collections, `in string` borrows, struct closures and LINQ-style iterators over managed pools and Patina.Runtime allocators.
   - Exit: a JSON parse-and-transform sample runs with zero steady-state allocations (the document's node classes from one arena, reset per document).
4. **Interop.**
   - BCL annotation pack, `[Owned]`/`[Borrowed]` metadata emission, `IDisposable` surfaces for C# callers, `Gc<T>`.
   - Exit: a Keen# library ships to NuGet and is used from a C# app with Patina enabled.
5. **Tooling and NativeAOT.**
   - `KeenSharp.Sdk`, `keensharp` CLI, language server with projected C# documents, NativeAOT publish.
   - Exit: the JSON sample publishes as a small native binary with fast startup.
6. **Native allocators (optional).**
   - `KeenSharp.Native`: native pools and arenas over `NativeMemory`, possibly a mimalloc binding.
   - Exit: the JSON sample moves to native backing with a one-line change per allocator and makes no GC allocations in steady state (measured in tests; clean under the optional analyzer).
7. **Later.** Native backend with a C ABI, `async` without allocation, compile-time query generators.

## Open questions

- [ ] Is the no-stored-borrows rule too strict for real code, or is an opt-in lifetime form needed later?
- [ ] How do inheritance and virtual destructors interact with moves and drops?
- [x] What is the right story for `async`? Resolved: `async` compiles as in C#, and owned values can be moved into and across `await`s. A state machine that suspends allocates on the GC heap, which is allowed; hot paths return `ValueTask` and use .NET's `PoolingAsyncValueTaskMethodBuilder`. Structured concurrency stays a possible later addition.
- [ ] Is `move` required at every by-value call site, or only a warning when omitted?
- [ ] When a non-constant size cannot fit a pool slot: fall back to the heap with a diagnostic, or fail? Today the explicit pattern covers it: rent the buffer with `Lease<T>.Rent(n)` (from `ArrayPool<T>.Shared`, exact length) and assign it to an owned field, which returns the old one. A possible later addition is a general variable-size pool over `ArrayPool<T>`, so `new(pool) T[n]` could take any length; not planned for now.
- [x] Should a method be able to opt in to its caller's allocator (`uses allocator`), or is passing allocators explicitly enough? Resolved: explicit allocator parameters. `uses allocator` was built and then rejected: it was a hidden parameter, and an explicit generic one (`ref TArena arena` where `TArena : struct, IArena`) says the same thing, is specialized the same way, and shows at every call where memory comes from. The result belongs to the caller's arena (`[return: RegionOf(nameof(arena))]`), so Patina checks it like any arena object (see "Arena objects and their regions").
- [ ] How much of the BCL needs annotating before Keen# feels usable?
- [ ] How do Keen# assemblies interact with C#'s new `unsafe` model property?
- [ ] Syntax for opting a type out of single ownership: `shared class`, an attribute, or "classes are shared unless marked owned"?
- [ ] Propagation syntax for `Result<T, E>` (Rust's `?`).
- [ ] Should a later version check thread safety, in the style of `Send` / `Sync`?

## Naming

**Keen#** (KeenSharp when spelled out; "Keen" in conversation) is the name. Keen means sharp, which places it in the C# family, and eager, which suits a language people should want to try. It is short, easy to say, and no programming language uses it.

| Identifier | Value |
| --- | --- |
| Namespace | `KeenSharp` |
| Libraries and NuGet IDs | `KeenSharp.*` (for example `KeenSharp.Sdk`) |
| GitHub org, repo and CLI | `keensharp` |
| File extension | `.ks` |

Plain `keen` is avoided as an identifier: the Keen.io analytics company owns the `keen` GitHub org and the `Keen.NET` NuGet package, and a Keen Code CLI agent exists. Earlier working names were CrustSharp and ScopeSharp. The source extension was `.keen` until Dec 15, 2026; `.ks` is shorter and matches the `KS` rule prefix, though Red Hat Kickstart files and some Java keystores also use it, so editors may mislabel `.ks` files until a Keen# grammar exists.

Headline: "Memory-efficient code without the memory management." Taglines: "C# without the garbage." and "Every allocation says where its memory comes from."
