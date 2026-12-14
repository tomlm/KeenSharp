# Milestone 2: the `.keen` front end

Dec 14, 2026. The working spec for milestone 2 in [design.md](design.md): desugar `move`, `take`, `gc` and `using new`;
lower owned classes with compiler-written drops; resolve `new` by scope.

**Exit criterion:** the spike workload compiles from `.keen` source with no hand-written `Dispose` calls. Two proofs:

1. **Samples:** the Router/Frame example from design.md, and the patterns in [patterns.md](patterns.md) that milestone 2
   covers: #1 (RAII/drop), #2 (use after move), #5 (`take`), #6 (consuming builder).
2. **The terminal:** `CellBuffer.Pooled` rewritten as `.keen` (`spike/CellBuffer.Keen`). It passes the same behavior
   tests and differential fuzzer as the hand-written version, allocates nothing in steady state, and benchmarks
   alongside it.

## Architecture

```text
.keen ──desugar──▶ marker C# ──bind (Roslyn)──▶ semantic model ──lower──▶ obj/keen/*.keen.cs ──Csc──▶ IL
          (tokens, #line)              (+ .cs files, references)    (CSharpSyntaxRewriter)   (Patina runs here)
```

- **`src/KeenSharp.Compiler`** (net10.0 library): the desugarer, the binder setup, the lowering rewriter, and
  Keen#-specific diagnostics. Pure functions over text and a `CSharpCompilation`, so tests can run it in memory.
- **`src/KeenSharp.Compiler.Cli`** (`keensharp`): `keensharp compile <files.keen> --ref <...> --cs <...> --out <dir>`.
  It runs out of process, like `keensharp-allocations`, so the Roslyn it loads never conflicts with the one hosting MSBuild.
- **Build integration** (`KeenSharp.Build.targets`): `.keen` files become `KeenCompile` items. Before `CoreCompile`,
  an incremental target runs `keensharp compile` with the project's references and other `.cs` files, writes
  `obj/<config>/keen/*.keen.cs` (not `.g.cs`; see [Phase 1 as built](#phase-1-as-built)), and adds them to `Compile`. `.cs` and `.keen` files share a project.
- **Source mapping:** generated code carries `#line` directives pointing at the `.keen` file. Diagnostics from Csc and
  Patina on the generated code then land on `.keen` lines, and so do breakpoints and stack traces.
- **Diagnostics:** Keen#-specific errors are `KEEN0xx`, printed in MSBuild canonical format at `.keen` locations.
  Ownership errors (use after move, leaks, implicit copies) come from Patina on the lowered code, through `#line`,
  so the compiler doesn't re-implement them.

## The language subset

Everything else in a `.keen` file is C# and passes through unchanged.

| Keen# | Meaning in milestone 2 |
| --- | --- |
| `class C` | Owned: move-only, dropped deterministically. (`shared class` stays out of scope; see design.md.) |
| `struct S` holding an owned field | Move-only, dropped like an owned value. Structs with no owned fields stay plain C# structs. |
| `T[]` with an owned element type, or allocated from a pool | An owned array. Dropping it drops its elements. |
| Types with Patina `[Owned]` (`Lease<T>`, `Pool<T>`, `Arena`, ...) | Owned, as in C# today. |
| `move x` | Transfer ownership out of a local, parameter or field (on a field it is the same as `take`); the source is empty afterwards. |
| `take this.f` | Move out of a field, leaving it empty. |
| `using new Pool<T>(...);` | An unnamed allocator. In a class body it belongs to each instance; in a block, to the rest of the block. It routes `new` for the types it serves. |
| `using Pool<T> name = new(...);` | The same, named, so code can talk to the allocator. |
| `new T[n]`, `new(x) T[n]` | Allocates from the nearest allocator that serves `T[]`, or from `x`. |
| `[ConsumesThis] R M()` (Patina's attribute) | A consuming method: calling it moves the receiver, and the receiver is dropped when the method returns, unless the method moved it. A method that returns `this` on every path is a fluent step: the compiler marks it `[ReturnsThis]`. (An earlier draft wrote `M(move this)`; see design.md, "Consuming methods".) |

## Lowering rules

The lowered C# is ordinary, readable C# that Patina strict checks.

1. **Moves are takes.** `move x` and `take this.f` lower to `global::Patina.Own.Take(ref x)`. The source is left at
   `default`, so dropping it later does nothing. Patina already understands `Own.Take`. This replaces Rust-style drop
   flags with "empty means already moved", which also covers conditional moves.
2. **Implicit moves.** `return x;` for an owned local `x` lowers to `return Own.Take(ref x);`. Temporaries
   (`Send(new Buffer())`) need nothing.
3. **Locals drop at scope end.** An owned local's remaining scope is wrapped in `try { ... } finally { <drop x> }`.
   Several owned locals nest, so they drop in reverse declaration order, after the locals declared after them.
   Dropping a class calls `x?.Dispose()`; dropping an owned struct calls `x.Dispose()` (which does nothing on `default`).
4. **Overwrites drop the old value.** Assigning to an owned field or array element lowers to
   `global::KeenSharp.Drop.Replace(ref target, value)`: store the new value, then drop the old one.
5. **Owned classes and structs** get `[global::Patina.Owned]`, `IDisposable`, `[global::Patina.Owns]` on owned fields,
   and a compiler-written `Dispose` that drops owned fields in reverse declaration order, then allocator fields in
   reverse declaration order. Allocators are dropped after the values allocated from them, as design.md requires.
6. **Owned arrays** lower to `global::KeenSharp.OwnedArray<T>` (elements not owned) or
   `global::KeenSharp.OwnerArray<T>` (elements owned; `Dispose` drops each one through a constrained call, with no
   boxing). Both are new `KeenSharp.Core` structs over a pool lease or, with no allocator, a plain GC array. They
   expose `Length`, a `ref` indexer, `Span` and `AsSpan(start, length)`, so typical array code reads the same.
7. **Allocator declarations:**
   - In a class body they become fields: `[Owns] private readonly Pool<T> __alloc0`, or the given name.
   - In a block they become locals, dropped at the end of the block (rule 3), after everything allocated from them.
8. **`new` resolution:** `new T[n]` with an allocator serving `T[]` in scope lowers to `alloc.New(n)`, wrapped as an
   owned array. Resolution order follows design.md: an explicit `new(x)`, then the innermost block allocator, then
   class allocators, otherwise the default. With no allocator, `new T[n]` is a GC array, as in C# (`OwnedArray<T>.New(n)`, which disposing simply lets go of).
   - **Library change:** `Pool<T>.New(int length)` returns a lease of `length <= SlotLength` elements.
9. *(Removed Dec 14, 2026.)* `gc { ... }` lowered to `Gc.Begin()`/`Gc.End()` markers that the allocation verifier
   exempted. It left the language with allocation verification ([plan.md](plan.md), decision 7).
10. **Consuming methods** (`[ConsumesThis]`): the method body is wrapped in `try { ... } finally { this.Dispose(); }`, so
    the receiver is released on every path, which is how Patina wants `this` discharged in a `[ConsumesThis]` method.
    Fields the body moved out with `take` are already empty. A body that moves `this` itself (returns it, passes it to an
    owning parameter, or calls another `[ConsumesThis]` method on it) gets no drop, and Patina checks the other paths
    (PAT001). The call site needs no `move`: `b.Build()` on an owned local or parameter lowers to
    `global::Patina.Own.Move(ref b).Build()`, so `b` is moved for Patina (a later use is PAT002) and empty at run time
    (its own drop does nothing). A borrowed receiver (`in`, `ref`, a field) is Patina's PAT028. A non-abstract instance
    method of a `.keen` class whose every `return` (or expression body) is `this` gets `[global::Patina.ReturnsThis]`,
    unless it has it already or is `[ConsumesThis]`, so the attribute reaches metadata; user code writes `[ReturnsThis]`
    only on abstract and interface methods.

## Keen# diagnostics (initial set)

| ID | When |
| --- | --- |
| KEEN001 | Syntax error in a Keen# form (for example `move` on an expression that isn't a variable or field) |
| KEEN002 | `take` on something other than a field |
| KEEN003 | Retired (Dec 14, 2026). It reported `new T[n]` with no allocator in a `NoGC` assembly; the levels are gone |
| KEEN004 | Retired (Patina 1.3.0). It required `move` on the receiver of a consuming method; with `[ConsumesThis]` the call site needs none. The ID is not reused |
| KEEN005 | Two unnamed allocators serving the same type in one scope (design.md, "Named and unnamed allocators") |
| KEEN006 | An owned local or parameter handed to a new owner without `move`: an argument to an owning parameter, or a value stored in an owned field (added in phase 1, see [Patina interplay](#patina-interplay)) |
| KEEN007 | `move` into a parameter that only borrows: nothing would own the value (added in phase 1) |
| KEEN008 | Info: `using var` on a value Keen# already drops at scope end (phase 2) |
| KEEN009 | A `uses allocator` method called with no allocator in scope (phase 3) |

Use after move, implicit copies and leaks are Patina's (PAT002, PAT010, PAT001) and show up at `.keen` locations.

## How .NET types fit

design.md ("How .NET types fit the ownership model") keeps BCL special cases to a minimum: ordinary .NET code keeps its
C# meaning, and a few existing .NET concepts are read as ownership or borrowing.

| design.md | Milestone 2 |
| --- | --- |
| `IDisposable` is drop | Phase 2. A `.keen` local or field whose type implements `IDisposable` and whose value the code created (`new`, or a call returning an owned value) is owned, like a Patina `[Owned]` type: dropped at scope end, moved with `move`. Disposable parameters borrow. `using var x = ...` still compiles; KEEN008 (info) says the `using` is redundant |
| `Span<T>`, `ReadOnlySpan<T>`, `in`, `ref` are borrows | Already true: spans are `ref struct`s, and Patina checks spans from owned values (PAT002/PAT003 after a reset or a move). Nothing to lower |
| Arrays follow `using new` | Phase 2 (rule 8): with a `Pool<T>` in scope, `new T[n]` comes from it. Without an allocator it is a GC array, as in C#: `OwnedArray<T>.New(n)`, which the allocation analyzer reports (KS004) in marked code. (Until Dec 14, 2026 it was rented from `ArrayPool<T>.Shared`.) |
| BCL calls are checked through annotation packs | Milestone 4 (interop). Until then, BCL methods are treated as Patina treats them today |
| `in string` borrows (`BorrowedTextHandler`) | Milestone 3 (core library) |
| `IMemoryOwner<T>` / `Memory<T>` in both directions | After v1 in design.md. Phase 2 already has `OwnedArray<T>` implement `IMemoryOwner<T>`, and an `IMemoryOwner<T>` from C# is owned through the `IDisposable` rule |

## Phases

1. **Phase 1, front end and owned classes** (done, Dec 2026; see [Phase 1 as built](#phase-1-as-built)):
   - the compiler skeleton, CLI and build integration, with `#line` mapping;
   - `move`/`take`, owned classes, local drops, overwrite drops (rules 1–5), and `gc { }` with verifier support (rule 9, since removed);
   - samples: patterns #1, #2, #5, and a reduced Router/Frame without `using new`.
2. **Phase 2, structs, arrays and allocators** (done, Dec 2026; see [Phase 2 as built](#phase-2-as-built)):
   - owned structs, owned arrays, allocator declarations and `new` resolution (rules 5–8), and consuming methods (rule 10);
   - the milestone 2 rows of [How .NET types fit](#how-net-types-fit): `IDisposable` values as owned values with
     KEEN008, and `OwnedArray<T>` as an `IMemoryOwner<T>`;
   - samples: pattern #6 and the full Router/Frame;
   - the terminal port, `spike/CellBuffer.Keen`, with its tests and benchmarks.
3. **Phase 3, owned classes from a scope allocator** (the `binarytrees.keen` benchmark):
   - **`new C(...)` routed by scope.** With an arena in scope that serves class instances, `new C(args)` lowers to
     a constructor run on memory from the arena: `ObjectArena<C>`-style recycled instances with a managed `Arena`, and with a
     `NativeArena` a struct-handle lowering of the class (the class becomes a struct; references become `C*` handles into
     a `NativeArena`), as `BinaryTrees.PooledGC` and `BinaryTrees.NoGC` do by hand today. Constructors run on reused
     memory, so they must assign every field (the compiler zeroes fields the constructor doesn't assign).
   - **Owned self-referential fields** (`TreeNode? left, right` in `TreeNode`): legal, since ownership is a tree.
   - **Drop elision for arena values.** A value from an arena isn't dropped one by one: the arena frees it with
     everything else. The compiler skips its drops (and the drops of what it owns, when those came from the same arena).
   - **`uses allocator`** (design.md's open question, the recommended answer): a method marked `uses allocator`
     allocates from its caller's allocator. It lowers to a hidden `ref` allocator parameter, generic over the
     allocator type so each backing gets its own code. Calls pass the caller's innermost allocator; KEEN009 when there
     is none.
   - **Hoisting.** `using new Arena();` inside a loop body lowers to one arena declared before the loop and `Reset()`
     at the end of each iteration, so the chunks are reused, as the hand-written lowerings do.
   - Exit: `binarytrees.keen` compiles with `Arena` and, changing that one line, with `NativeArena`; its output matches
     `expected/`; and `run-hyperfine.ps1` times the compiler's output next to the hand-lowered programs and Rust.

## Not in milestone 2

Struct closures and LINQ-style iterators (milestone 3), owned collections beyond arrays (milestone 3), `in string`
borrows (milestone 3), `shared class`, aliasing-XOR-mutability and disjoint-borrow checks beyond
what Patina does today, owned classes from an `ObjectPool` outside an arena scope, and IDE support (milestone 5).

## Phase 1 as built

Phase 1 is in `src/KeenSharp.Compiler`, `src/KeenSharp.Compiler.Cli`, `src/KeenSharp.Build`, `samples/Keen.Samples` and
`tests/KeenSharp.Compiler.Tests`.

### Using it

- **Build:** `.keen` files in a project that imports `KeenSharp.Build.targets` are `KeenCompile` items (all `**/*.keen`;
  `EnableDefaultKeenCompileItems=false` turns the glob off). The `KeenSharpCompile` target runs after `BeforeCompile`
  (so the SDK's own generated `Compile` items, such as global usings, are bound too), is incremental (`.keen` files,
  the other `Compile` items, `@(ReferencePath)`, the compiler and the options are its inputs), and writes
  `$(IntermediateOutputPath)keen\<name>.keen.cs`, which joins `Compile` and `FileWrites`. `KeenSharpCompilerPath`
  points at `keensharp.dll` (in this repo, `Directory.Build.targets` points it at `src/KeenSharp.Compiler.Cli` and adds
  a build-order reference to it for projects that have `.keen` files).
- **CLI:** `keensharp compile --out <dir> [--ref <dll>]... [--refs-file <list>] [--cs <file>]... [--cs-file <list>]
  [--lang-version <v>] [--define <A;B>] [--nullable <setting>] [--unsafe] [@<response file>] <file.keen>...`. Errors
  print as `file(line,col): error KEEN0xx: message`; exit code 0, 1 (Keen# errors, nothing written) or 2 (usage).
  `.keen` file names must be unique in a project (KEEN000 otherwise).

### How the rules came out

| Rule | `.keen` | Lowered |
| --- | --- | --- |
| 1 | `Keep(move a);` | `Keep(global::Patina.Own.Move(ref a));` (Patina's clearing move, below) |
| 1 | `var b = take this.f;` (or `move this.f`) | `var b = global::Patina.Own.Take(ref this.f);` |
| 2 | `return r;` (owned local or parameter) | `return global::Patina.Own.Take(ref r);` |
| 3 | `var a = new Res(); ...` | `var a = new Res(); try { ... } finally { a?.Dispose(); }` (struct: `a.Dispose();`) |
| 3 | `void Keep(Res r) { ... }` | `void Keep([global::Patina.Owns] Res r) { try { ... } finally { r?.Dispose(); } }` |
| 4 | `_value = move value;` | `global::KeenSharp.Drop.Replace(ref _value, global::Patina.Own.Move(ref value));` |
| 5 | `class Holder { Res _value; }` | `[global::Patina.Owned] class Holder : global::System.IDisposable { [global::Patina.Owns] Res _value; public virtual void Dispose() { global::Patina.Own.Take(ref this._value)?.Dispose(); } }` |

`KeenSharp.Core` gained `Drop.Replace<[MoveSafe] T>([AllowNull, NotNullIfNotNull(nameof(value))] ref T slot, [Owns] T value)
where T : IDisposable?` (stores, then drops the old value through a constrained call, no box). It also gained `Gc.Begin()`/`Gc.End()` for
`gc { }`, removed on Dec 14, 2026 with the rest of allocation verification.

### Where phase 1 differs from the spec above, and why

- **Output files are `*.keen.cs`, not `*.g.cs`.** Roslyn treats `.g.cs` files (and `<auto-generated>` headers) as
  generated code, and Patina, like most analyzers, skips generated code: it would never check the lowered code.
- **Rule 1 lowers `move x` on a local or parameter to `Own.Move(ref x)`, not `Own.Take(ref x)`.** See
  [Patina interplay](#patina-interplay). Fields still use `Own.Take`, and so does rule 2.
- **Rule 3 covers by-value owned parameters too.** design.md says a by-value owned parameter takes ownership, so a
  `.keen` method's owned parameters get `[Owns]` and are dropped when the method returns. Borrowing is `in` or `ref`.
  An expression-bodied member with owned parameters becomes a block body.
- **Two more diagnostics, KEEN006 and KEEN007** (see [Patina interplay](#patina-interplay)).
- **Owned fields lose `readonly`**: dropping and `take` write them.
- **A hand-written `Dispose()` in a `.keen` class runs first**, like Rust's `Drop::drop`, and the compiler drops the
  fields after it (`try { body } finally { field drops }`). The compiler-written `Dispose` is `virtual` on an unsealed
  class; a `.keen` class derived from another overrides it and calls `base.Dispose()` last.
- **Several owned declarators in one statement** (`Res a = ..., b = ...;`) are split, so `a` is dropped even when
  `b`'s initializer throws. An owned local declared without an initializer starts as `default!`.
- **Rule 4 covers fields only.** Array elements are phase 2. Reassigning an owned *local* stays a plain assignment:
  Patina reports overwriting a live owned local (PAT001), and assigning after a `move` is fine.
- **`take this`/`move this`** is KEEN001 for now: consuming methods are phase 2.

### `#line` mapping

The lowered file uses classic `#line N "path.keen"` directives. Every token copied from the source carries its `.keen`
line and column, and the writer emits a directive only where a line would otherwise map wrong, padding a token that
had to move to its original column. So C# and Patina diagnostics land on the right `.keen` line, and on the right
column for lines the lowering did not rewrite. Sequence points and stack traces show `.keen` lines (tested). The
`try`/`finally` scaffolding is `#line hidden`; the drops map to the closing brace of their scope, where the debugger
shows the value going out of scope; the compiler-written `Dispose` maps to the class declaration line. Span directives
(`#line (l, c) - (l, c)`) were not needed for line accuracy.

### Patina interplay

Patina strict runs on the lowered code, so the lowering must not cause false positives, and the mistakes Keen# makes
errors must still be reported. What phase 1 found, against Patina.NET 1.2.0 (items 1 and 2 are resolved in Patina 1.3.0;
see the end of this section):

1. **`Own.Take(ref x)` hides use after move.** Patina treats a variable after `Own.Take(ref x)` as unassigned
   (`OwnState.Unassigned`), so a later `x.Use()` is not reported at all: rule 1 as specified would lose PAT002, the
   pattern #2 error. (For a nullable class, the C# compiler's CS8602 fires instead; for a struct such as `Lease<T>`,
   nothing does.) `Own.Move(x)` gives PAT002, but does not clear `x`, so the drop at scope end would dispose a value
   that now belongs to someone else.
2. **A drop after a move is reported.** With `Own.Move`, the drop in the `finally` (`x?.Dispose()`, or any use of `x`,
   including `ref x`) is PAT002/PAT003: Patina has no state for "moved and cleared, so dropping it does nothing".

   **Workaround (until Patina 1.3.0, now removed):** each lowered file that moved got a `file`-local copy of
   `Patina.Own` with one extra overload, `Move<T>(ref T location)`, which returned the value and cleared the variable,
   and the drops sat between `#pragma warning disable/restore PAT002, PAT003`. A file-scoped namespace in such a file
   became a block namespace so the copy could follow it.
3. **An implicit transfer is silent.** Passing an owned local to an `[Owns]` parameter without `Own.Move`, or storing
   it with `Drop.Replace`, is a legal implicit move for Patina, but the lowered local still holds the value and would be
   dropped at scope end: two owners at run time. Keen# requires `move` there anyway (design.md), so the compiler
   reports it: **KEEN006**. The opposite, `move` into a parameter that only borrows, would empty the variable with no
   new owner (Patina counts it as an unverifiable transfer, PAT019 at Info): **KEEN007**.
4. **Generated code is skipped** (above): the reason for `*.keen.cs`.

Checked and fine: an implicit copy `var b = a;` is PAT010 at the `.keen` line (since Patina 1.3.0, also PAT002 at the
drop of `a`, below); a move inside a loop of a local declared outside it is PAT012; `Own.Take(ref this.f)?.Dispose()` in the compiler-written
`Dispose` satisfies PAT006; `Drop.Replace` builds in KeenSharp.Core under strict Patina; struct owned values
(`Lease<T>`) in locals, parameters and fields are quiet; the samples are quiet. PatinaStrict matters: PAT010 and
PAT003 are warnings by default.

**Patina 1.3.0 removed the workaround.** It added the clearing move this section asked for: `Own.Move(ref x)` returns
the value, resets `x` to `default`, and leaves `x` moved (a later read is PAT002, assigning it again revives it), while
dropping what is left (`x?.Dispose()`, or `x.Dispose()` on a struct) is quiet and counts as releasing it on the paths
where it wasn't moved. Rule 1 now lowers `move x` on a local or parameter to Patina's own
`global::Patina.Own.Move(ref x)`. The file-local copy of `Own`, the block namespace it needed and the drop pragmas are
gone, and the whole solution builds under strict Patina with no suppression. Two consequences:

- Patina's `Own.Take(ref T? location)` writes `null` into the location, so taking a non-nullable reference field
  (`take _value`, and the compiler-written `Dispose`) is CS8601. The lowering writes `Own.Take(ref _value!)` there; the
  copy's `Take(ref T location)` had hidden it.
- A drop after a move that doesn't clear is still reported, as it should be. The one shape left is an implicit copy:
  `var a = new Res(); var b = a;` is PAT010 at the copy, and the drop of `a` at the end of its scope is PAT002, since
  `a` still holds the value `b` now owns (it would be disposed twice). The pragma used to hide the second report; the
  code is an error either way.

### Not handled in phase 1

- Owned values held by `out var` declarations, pattern variables, `foreach` variables and `using` locals are left to
  C# and Patina (no compiler-written drop). Lambda parameters are not owned. Auto-properties of owned type are not
  dropped; use a field. Primary-constructor parameters are not owned.
- Owned structs, owned arrays, allocators, `new` resolution and consuming methods (phase 2). A `.keen` struct is plain
  C#.
- A partial owned class split across files gets its `Dispose` in its first declaration, and drops the owned fields of
  its `.keen` parts only.
- `move`/`take` are keywords only before an identifier or `this`: a type named `move` used in
  a declaration (`move x;`) would be misread.

## Phase 2 as built

Phase 2 is in `src/KeenSharp.Compiler` (the desugarer, `OwnershipFacts`, and `Lowerer.Phase2.cs` next to the phase 1
rules), `src/KeenSharp.Core` (`OwnedArray<T>`, `OwnerArray<T>`, `Pool<T>.New(int)`), `samples/Keen.Samples`
(`Builder.keen`, `Router.keen`), `spike/CellBuffer.Keen`, and the tests in `tests/KeenSharp.Compiler.Tests`
(`Phase2LoweringTests` and additions to the desugar, shape and diagnostic tests), `tests/KeenSharp.Core.Tests`
(`OwnedArrayTests`) and `tests/CellBuffer.Tests`.

### The terminal port

`spike/CellBuffer.Keen/KeenTerminal.keen` is `CellBuffer.Pooled`'s `PooledTerminal` line for line, with no hand-written
`Dispose` call. What the C# version did by hand and the Keen# version leaves to the compiler:

| `PooledTerminal.cs` (hand-written) | `KeenTerminal.keen` |
| --- | --- |
| `[Owns] Pool<BufferCell> _pool;` declared first, with a comment about drop order | `using Pool<BufferCell> pool;`: an allocator, dropped after everything else the terminal owns |
| `Line[]` rented from `ArrayPool<Line>.Shared`, cleared, returned on every resize and in `Dispose` | `OwnerArray<Line> _lines;` and `_lines = new OwnerArray<Line>(Lease<Line>.Rent(n));`: an owned array of owned lines, rented explicitly; assigning drops the old ring (since Dec 14, 2026; it was `new Line[n]`) |
| `line.Cells = Own.Escape(_pool.New());` | `line.Cells = new BufferCell[pool.SlotLength];`: the pool serves `BufferCell[]` |
| `LineAt(i).Cells.Dispose();` before overwriting, popping or trimming a line | `LineAt(i) = default;`: assigning to an owned location drops what it held |
| `LineAt(line) = LineAt(line + 1);` (a copy Patina can't see) | `LineAt(line) = take LineAt(line + 1);` |
| A `Dispose` that walks the ring, returns the ring, then disposes the pool | The compiler-written drop; the hand-written `Dispose` only decrements the live count |
| `Rebuild`: return each old lease, return the old ring, dispose the old pool, in that order | `_lines = move lines; pool = move newPool;`: each assignment drops the old value, in statement order |

It is clean under the allocation check (96 methods, 0 violations, nothing exempted; the hand-written `Pooled` has 90 methods)
under strict Patina with no pragma (the drop pragmas phase 1 emitted are gone since Patina 1.3.0).
`tests/CellBuffer.Tests` runs it as a fifth implementation (`Buffers.Keen`): the 18 behavior tests, the differential fuzzer against the baseline (40
seeds × 500 operations, with the one-lease-per-line check after every step), and `KeenAllocationTests`, the
`PooledAllocationTests` scenarios (zero GC allocations after warm-up for printing, scrolling at capacity, region
scrolls, erases and resizes; every lease back after a drop). 65 tests, all passing.

**Benchmarks** (`benchmarks/CellBuffer.Benchmarks`, which now has a `Keen_*` method next to every `Pooled_*` one).
BenchmarkDotNet 0.15.8, .NET 10.0.16 (JIT), i7-1360P laptop, Windows 11, Release. First a `--job short` run (3
iterations, 3 warmups, 1 launch) of the baseline, `Pooled` and `Keen` together; then, because the short job's error
bars on the scroll rows were as large as the differences, the three scroll rows again with BenchmarkDotNet's default
job (`Pooled` and `Keen` only). This laptop varies 20–30% between runs; compare within a row.

| Scenario | Baseline | Pooled (hand-written) | Keen (compiled) | Keen allocated |
| --- | --- | --- | --- | --- |
| Print a full screen (short job) | 37.9 µs | 35.4 µs | 33.8 µs | 0 |
| Erase the screen (short job) | 27.5 µs | 22.4 µs | 24.0 µs | 0 |
| Resize 240×67 → 200×50 → back, full scrollback (short job) | 1,557 µs, 8.9 MB | 102.6 µs, 24 B | 113.4 µs, 12 B | 12 B (see below) |
| Scroll at capacity (default job) | | 295.3 ns | 252.0 ns | 0 |
| Region scroll, rows 1–65 (default job) | 1,036 ns (short), 4,896 B | 1,009 ns | 1,163 ns (+15%) | 0 |
| Scroll down (default job) | 1,409 ns (short), 4,896 B | 1,111 ns | 1,212 ns (+9%) | 0 |
| Scroll while scrollback fills (monitoring job, 20 single shots) | 2.2 µs, 4.75 KB/line | 1.8 µs, 5.02 KB/line | 2.2 µs, 5.02 KB/line | 5.02 KB/line (arrays rented the first time, as `Pooled`) |

**The ring is rented explicitly (Dec 14, 2026).** Since `new T[n]` with no allocator in scope became a GC array, as in
C# (design.md, "How .NET types fit the ownership model"), the terminal rents its ring explicitly instead:
`_lines = new OwnerArray<Line>(Lease<Line>.Rent(n))`, in the constructor and on resize. `Lease<T>.Rent` rents from
`ArrayPool<T>.Shared` with an exact `Length` and returns the array with `clearArray: true` when `T` holds references,
so the shared pool keeps no old lines alive. The field is an `OwnerArray<Line>` rather than a bare `Lease<Line>`, because
a lease doesn't drop its elements and each line owns a cell buffer. Assigning a new ring drops the old one: every line
left in it returns its buffer, then the array goes back to the shared pool, so resize needs no manual return. A
short-job rerun gives `Pooled` 110.7 µs / 12 B, `Keen` 132.0 µs / 12 B, `NativePooled` 101.9 µs / 0 B, all within this
job's error. `KeenAllocationTests` again checks that resizes allocate nothing after warm-up, and no member needs
`[AllocationFree(false)]`.

Allocations are the same as the hand-written version in every row: nothing in steady state, and the same first-time
array rents while scrollback fills (the resize row's 12–24 B is BenchmarkDotNet's measurement floor). Print, erase,
resize and scroll-at-capacity are within noise of `Pooled`. The region scroll and scroll down are 9–15% slower: they
shift ~65 lines by one, and where `Pooled` copies each line entry, the compiled code moves it (`Own.Take`, which also
clears the source slot) and stores it through `Drop.Replace`, which checks the slot it overwrites (empty) for a value to
drop. That is the price of not trusting a copy; eliding the drop of a slot known to be empty (just taken) would
recover most of it, and is a compiler optimization left for later.

### How the rules came out

| Rule | `.keen` | Lowered |
| --- | --- | --- |
| 5 | `struct Line { public byte[] Cells; public bool Wrapped; }` | `[global::Patina.Owned] struct Line : global::System.IDisposable { [global::Patina.Owns] public global::KeenSharp.OwnedArray<byte> Cells; ... public void Dispose() { global::Patina.Own.Take(ref this.Cells).Dispose(); } }` |
| 6 | `private Res[] _items;` | `[global::Patina.Owns] private global::KeenSharp.OwnerArray<Res> _items;` |
| 6 | `byte[] Copy(in byte[] source)` | `global::KeenSharp.OwnedArray<byte> Copy(in global::KeenSharp.OwnedArray<byte> source)` |
| 7 | `using new Pool<int>(4, 8);` (class body) | `[global::Patina.Owns] Pool<int> __keenAlloc0 = new Pool<int>(4, 8);`, dropped after the owned fields |
| 7 | `using Pool<byte> bytes = new(4, 64);` (class body) | `[global::Patina.Owns] Pool<byte> bytes = new(4, 64);` |
| 7 | `using new Pool<int>(2, 4);` (block) | `var __keenAlloc0 = new Pool<int>(2, 4); try { ... } finally { __keenAlloc0.Dispose(); }` |
| 8 | `var a = new int[n];` (a `Pool<int>` in scope) | `var a = new global::KeenSharp.OwnedArray<int>(__keenAlloc0.New(n));` |
| 8 | `_lines = new Line[n];` (nothing serves `Line[]`) | `global::KeenSharp.Drop.Replace(ref _lines, global::KeenSharp.OwnerArray<Line>.New(n));` |
| 8 | `var b = new(other) long[4];` | `var b = new global::KeenSharp.OwnedArray<long>(other.New(4));` |
| 4 | `items[i] = new Res("b");`, `LineAt(i) = default;` | `global::KeenSharp.Drop.Replace(ref items[i], new Res("b"));`, `global::KeenSharp.Drop.Replace(ref LineAt(i), default);` |
| 1 | `lines[i] = take LineAt(j);` | `global::KeenSharp.Drop.Replace(ref lines[i], global::Patina.Own.Take(ref LineAt(j)));` |
| 10 | `[ConsumesThis] public Request Build() => new Request(take _body);` | `[ConsumesThis] public Request Build() { try { return new Request(global::Patina.Own.Take(ref _body)); } finally { this.Dispose(); } }` |
| 10 | `var r = b.Build();` (`b` an owned local) | `var r = global::Patina.Own.Move(ref b).Build();` |
| 10 | `public B Url(string u) { _url = u; return this; }` | `[global::Patina.ReturnsThis] public B Url(string u) { _url = u; return this; }` |

`KeenSharp.Core` gained `OwnedArray<T>` (an `[Owned]` struct over a GC array or a `Pool<T>`
lease's buffer, with the lease's double-return guard; `Length`, a bounds-checked `ref` indexer, `Span`, `Memory`,
`AsSpan()`, `AsSpan(start)`, `AsSpan(start, length)`, `Slice` for ranges, a `Span<T>.Enumerator` for `foreach`;
`IMemoryOwner<T>`), `OwnerArray<T>` (the same over owned elements; `Dispose` drops each element with
`Drop.Replace(ref items[i], default!)`, a constrained call with no box), and `Pool<T>.New(int length)` /
`TryNew(int, out Lease<T>)`. The allocation analyzer lists `OwnedArray<T>` and `OwnerArray<T>` as recognized pools, so
it doesn't report them.

### Where phase 2 differs from the spec above, and why

- **Which `T[]` is owned.** A rank-1 `T[]` written in a `.keen` field, parameter, return type or property is an owned
  array. A local is one when it is declared `T[] a;`, or initialized (`var` or `T[]`) with `new T[n]`, `new(x) T[n]`, a
  call returning an owned array, or a `move`/`take` of one. Not owned, so still plain arrays: `params` parameters, a
  static `Main`'s arguments, static fields, and locals or fields initialized with a GC array (`{ 1, 2 }`, `[1, 2]`,
  `s.Split(',')`). Otherwise `string[] parts = s.Split(',')` and lookup tables would stop compiling.
- **`new T[n]` is lowered where an owned array is expected, not everywhere.** The spec routes every `new T[n]`. As
  built, it becomes an owned array when it initializes or is assigned to an owned array, is passed to an owned-array
  parameter, or is returned from a method returning one. Elsewhere (an argument to a C# method taking `byte[]`) it stays
  a GC array, so C# APIs keep working; the optional analyzer reports it (KS001) in marked members.
- **Owned arrays read like arrays, with a span-shaped surface.** `Length`, `a[i]` (by `ref`), ranges, `foreach` and
  `AsSpan(...)` work the same before and after lowering. Array-only APIs (`Array.Clear(a)`, `a.CopyTo(...)`, passing `a`
  where a `T[]` or `Span<T>` is expected) don't; write `a.AsSpan()`. The binding compilation still sees `T[]`, so
  `AsSpan` is the spelling that binds in both.
- **`OwnerArray<T>` is not an `IMemoryOwner<T>`.** A `Memory<T>` over owned values would let them be copied. Only
  `OwnedArray<T>` is.
- **Allocator fields are not `readonly`**, like owned fields in phase 1: the compiler-written `Dispose` takes them.
  A named one can be assigned, which drops the old allocator (rule 4); the terminal's resize replaces its pool that
  way. `using Pool<T> name;` with no initializer is allowed in a type body, so a constructor can size the pool from
  its arguments.
- **What an allocator serves.** `KeenSharp.Pool<T>` serves `T[]`. Any other `using new X(...)` is still an owned
  field or local, dropped after the owned values, but serves nothing until phase 3 (`Arena` serving `new C(...)`). In
  a block, a named `using` of a type that serves nothing is a C# `using` declaration, as before.
- **KEEN005** is reported at the later declaration when two allocators in one class body, or declared directly in one
  block, serve the same type and either is unnamed. Two named class allocators make a plain `new T[n]` ambiguous: KEEN005
  at the `new`. Two named allocators in nested blocks don't conflict (the inner one shadows).
- **`move`/`take` reach into arrays and ref returns.** `take a[i]` (an array element) and `take LineAt(i)` (a call
  returning by `ref`) lower to `Own.Take(ref ...)`; `move` of a call that doesn't return by `ref` is still KEEN001, now
  reported by the lowering (the desugarer can't tell the two apart). Rule 4 covers elements of owned arrays of owned
  values and ref-returning calls of an owned type, besides fields.
- **Overwrites store, then drop.** `x = new ...` creates the new value before the old one drops (Rust's order too).
  With a pool at capacity that matters: the terminal's region scroll drops the top line first (`LineAt(top) =
  default;`) so its buffer is back before the new line takes one. `= default` is the drop idiom, Rust's `drop(x)`.
- **Consuming methods are Patina's `[ConsumesThis]` (since Patina 1.3.0).** As first built, `M(move this)` desugared to
  a trailing marker parameter (`global::__KeenThis __keenThis = default`), the builder steps were consuming methods that
  returned `this` behind a drop flag (`__keenKeep`), and a call needed `move` on its receiver (KEEN004). design.md now
  writes the attribute instead, and Patina 1.3.0 checks it: the call moves the receiver (a later use is PAT002,
  "consumed by 'Build()'" when written by hand), a borrowed receiver is PAT028, and the method must discharge `this`
  (PAT001). So the marker, the drop flag and KEEN004 are gone; `move this` in a parameter list is KEEN001, naming the
  attribute ("'move this' was replaced by the [ConsumesThis] attribute: write '[ConsumesThis] public R Build()'"). The
  compiler recognizes the attribute the way Patina does: on the method, a method it overrides, or an interface method
  it implements. On a type that isn't owned, the compiler writes no drop (Patina reports the attribute there, PAT027).
- **The call moves the receiver with a clearing move.** Patina moves `b` for `b.Build()` but doesn't clear it, so the
  drop at the end of `b`'s scope would be PAT002 and, at run time, a second `Dispose`. The lowering writes
  `Own.Move(ref b).Build()` for an owned local or parameter; `(move b).Build()` lowers to the same. Patina's message
  for a later use is then "used after it was moved" rather than "consumed by 'Build()'".
- **`[ReturnsThis]` is inferred, on classes only.** The fluent steps are plain methods that return `this`; Patina needs
  `[ReturnsThis]` to treat `b.Url(u);` as a borrow of `b` and `new B().Url(u).Build()` as one owner flowing through the
  chain. The compiler emits it on a non-abstract instance method of a `.keen` class whose every return is `this` (in
  parentheses or a cast too; returns inside lambdas and local functions don't count), returning the class, a base class
  or an interface of it, and not async. A struct's `return this` is a copy, not the receiver, so structs don't get it.
- **Disposable parameters borrow.** design.md says a by-value parameter of an owned type takes ownership; for the
  `IDisposable` rule that would close every `Stream` or `Socket` passed to a `.keen` method (Router's `Pump(Socket)`).
  So a value is owned by the `IDisposable` rule only where the code creates it: a local initialized by `new` or a call
  (not a variable, field or property read), or a field of a `.keen` owned type that some assignment in the type gives a
  created value. `Task` and its subclasses are excluded (disposing a running task throws).
- **KEEN008 is info**, printed as `info KEEN008` by the CLI (MSBuild shows it as a message); the `using var` stays C#.

### Patina interplay

What phase 2 found, against Patina.NET 1.2.0:

1. **Element moves and ref-return moves are quiet.** `Own.Take(ref a[i])`, `Own.Take(ref LineAt(i))` and
   `Drop.Replace(ref LineAt(i), ...)` need nothing: Patina accepts a `ref` to an element or a ref-returning call. The
   hand-written `Pooled` needed `Own.Escape` to store a lease in a ring entry; the lowered code stores through
   `Drop.Replace`, whose `[Owns]` parameter Patina understands.
2. **Patina still doesn't track owners inside array elements**, so it can't see a line that is never dropped. In the
   Keen# version that can't happen by construction: the compiler drops `OwnerArray<T>` elements and every overwrite.
3. **PAT026 on owned element types.** `OwnerArray<Res>` with a move-only `Res` needs `OwnerArray<[MoveSafe] T>`, and
   then `OwnerArray<T>`'s own use of `OwnedArray<T>` and `Lease<T>` (whose `T` isn't `[MoveSafe]`, because they expose
   `Memory<T>`) is PAT026. Those types hold the array and never copy an element, so `KeenSharp.Core` suppresses PAT026
   around those three lines.
4. **Consuming methods** (since Patina 1.3.0, `[ConsumesThis]`). `b.Build()` and `(move b).Build()` both lower to
   `Own.Move(ref b).Build()`, so a later use of `b` is PAT002 at the `.keen` line and `b`'s own drop is quiet. Inside the
   method, Patina treats `this` like an `[Owns]` parameter; the compiler's `this.Dispose()` in the `finally` releases it
   on every path, so PAT001 is quiet, also when the body took some fields first. A call on an `in` parameter is PAT028
   at the `.keen` line. A fluent chain on a temporary, with the inferred `[ReturnsThis]` on its steps, is quiet.
5. **An explicit `Dispose()` on an owned local is PAT004** at the compiler's drop ("may already have been released"):
   correct, since Keen# code doesn't call `Dispose`.

**Patina changes that would help** (not made here): a way to mark a generic type as holding `T` without copying it
that doesn't also forbid `Memory<T>` members (or treating `Memory<T>` as a borrow, as `Span<T>` is), which would remove
the PAT026 pragma; and ownership tracking through array elements (`ref a[i]`), which would let Patina check
hand-written C# rings like `CellBuffer.Pooled`. Phase 1's request, a recognized clearing move, shipped in Patina 1.3.0
(`Own.Move(ref x)`), and the drop pragmas are gone.

### Not handled in phase 2

- `T[]` in generic arguments (`List<byte[]>`), lambda parameters, indexers, delegates, interface implementations and
  `ref T[]` locals (write `ref var`) is not rewritten. Multi-dimensional arrays, array initializers and `stackalloc`
  stay C#. There is no `new(heap) T[n]`.
- A `new T[n]` in a field or property initializer comes from the default, not a class allocator: an initializer
  can't reach `this`. Assign it in a constructor to use the class allocator.
- Only `KeenSharp.Pool<T>` serves arrays. `NativePool<T>` (an owned array over native memory) and `Arena` are not
  allocators for `new` yet; `new C(...)` from an allocator is phase 3.
- The lifetime rules in design.md ("values from a class-scoped allocator may not leave the instance") are not checked:
  a frame from Router's pool can be returned to a caller. The pool's debug guard (disposing a pool with leases out
  throws) catches it at run time.
- Copying an owned struct is Patina's PAT010; the compiler doesn't add its own check. A `Span<T>` over an
  `OwnerArray<T>` can copy elements out, like any span.
- A `readonly struct` with owned fields, records with owned fields, and a conditional-access consuming call
  (`b?.Build()`) are not handled.
