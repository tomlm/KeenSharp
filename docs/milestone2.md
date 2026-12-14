# Milestone 2: the `.ks` front end

Dec 14, 2026. The working spec for milestone 2 in [design.md](design.md): desugar `move`, `take`, `gc` and `using new`;
lower owned classes with compiler-written drops; resolve `new` by scope.

> **Later changes.** Scope routing (`using new`, `uses allocator`) was replaced by explicit allocators: see
> [Explicit allocators](#explicit-allocators-after-arena-regions). Patina 1.4.1 renamed `[ConsumesThis]` to `[Consuming]`
> and `[ReturnsThis]` to `[return: This]`; this document uses the new names.

**Exit criterion:** the spike workload compiles from `.ks` source with no hand-written `Dispose` calls. Two proofs:

1. **Samples:** the Router/Frame example from design.md, and the patterns in [patterns.md](patterns.md) that milestone 2
   covers: #1 (RAII/drop), #2 (use after move), #5 (`take`), #6 (consuming builder).
2. **The terminal:** `CellBuffer.Pooled` rewritten as `.ks` (`spike/CellBuffer.Keen`). It passes the same behavior
   tests and differential fuzzer as the hand-written version, allocates nothing in steady state, and benchmarks
   alongside it.

## Architecture

```text
.ks ──desugar──▶ marker C# ──bind (Roslyn)──▶ semantic model ──lower──▶ obj/keen/*.ks.cs ──Csc──▶ IL
          (tokens, #line)              (+ .cs files, references)    (CSharpSyntaxRewriter)   (Patina runs here)
```

- **`src/KeenSharp.Compiler`** (net10.0 library): the desugarer, the binder setup, the lowering rewriter, and
  Keen#-specific diagnostics. Pure functions over text and a `CSharpCompilation`, so tests can run it in memory.
- **`src/KeenSharp.Compiler.Cli`** (`keensharp`): `keensharp compile <files.ks> --ref <...> --cs <...> --out <dir>`.
  It runs out of process, like `keensharp-allocations`, so the Roslyn it loads never conflicts with the one hosting MSBuild.
- **Build integration** (`KeenSharp.Build.targets`): `.ks` files become `KeenCompile` items. Before `CoreCompile`,
  an incremental target runs `keensharp compile` with the project's references and other `.cs` files, writes
  `obj/<config>/keen/*.ks.cs` (not `.g.cs`; see [Phase 1 as built](#phase-1-as-built)), and adds them to `Compile`. `.cs` and `.ks` files share a project.
- **Source mapping:** generated code carries `#line` directives pointing at the `.ks` file. Diagnostics from Csc and
  Patina on the generated code then land on `.ks` lines, and so do breakpoints and stack traces.
- **Diagnostics:** Keen#-specific errors are `KEEN0xx`, printed in MSBuild canonical format at `.ks` locations.
  Ownership errors (use after move, leaks, implicit copies) come from Patina on the lowered code, through `#line`,
  so the compiler doesn't re-implement them.

## The language subset

Everything else in a `.ks` file is C# and passes through unchanged.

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
| `[Consuming] R M()` (Patina's attribute) | A consuming method: calling it moves the receiver, and the receiver is dropped when the method returns, unless the method moved it. A method that returns `this` on every path is a fluent step: the compiler marks it `[return: This]`. (An earlier draft wrote `M(move this)`; see design.md, "Consuming methods".) |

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
10. **Consuming methods** (`[Consuming]`): the method body is wrapped in `try { ... } finally { this.Dispose(); }`, so
    the receiver is released on every path, which is how Patina wants `this` discharged in a `[Consuming]` method.
    Fields the body moved out with `take` are already empty. A body that moves `this` itself (returns it, passes it to an
    owning parameter, or calls another `[Consuming]` method on it) gets no drop, and Patina checks the other paths
    (PAT001). The call site needs no `move`: `b.Build()` on an owned local or parameter lowers to
    `global::Patina.Own.Move(ref b).Build()`, so `b` is moved for Patina (a later use is PAT002) and empty at run time
    (its own drop does nothing). A borrowed receiver (`in`, `ref`, a field) is Patina's PAT028. A non-abstract instance
    method of a `.ks` class whose every `return` (or expression body) is `this` gets `[return: global::Patina.This]`,
    unless it has it already or is `[Consuming]`, so the attribute reaches metadata; user code writes `[return: This]`
    only on abstract and interface methods.

## Keen# diagnostics (initial set)

| ID | When |
| --- | --- |
| KEEN001 | Syntax error in a Keen# form (for example `move` on an expression that isn't a variable or field) |
| KEEN002 | `take` on something other than a field |
| KEEN003 | Retired (Dec 14, 2026). It reported `new T[n]` with no allocator in a `NoGC` assembly; the levels are gone |
| KEEN004 | Retired (Patina 1.3.0). It required `move` on the receiver of a consuming method; with `[Consuming]` the call site needs none. The ID is not reused |
| KEEN005 | Retired with scope routing. It reported two unnamed allocators serving the same type in one scope. The ID is not reused |
| KEEN006 | An owned local or parameter handed to a new owner without `move`: an argument to an owning parameter, or a value stored in an owned field (added in phase 1, see [Patina interplay](#patina-interplay)) |
| KEEN007 | `move` into a parameter that only borrows: nothing would own the value (added in phase 1) |
| KEEN008 | Info: `using var` on a value Keen# already drops at scope end (phase 2) |
| KEEN009 | Retired with `uses allocator`. It reported a `uses allocator` method called with no allocator in scope. The ID is not reused |
| KEEN010 | An owned class that can't come from the arena asked for: `new(arena) C()` of a class whose drop does something (an arena never runs drops), a native class created without a `NativeArena`, a class allocated from both an `Arena` and a `NativeArena`, or a native class with a managed field (phase 3); also `new(pool) C()` of a class an `InstancePool<C>` can't reuse, or one that is also an arena class |
| KEEN011 | A leftover `using new A(...);` (block or class scope) or `using A name` in a type body: scope routing was removed. The message gives the fix: declare the allocator as a local or field and write `new(x)` at each allocation |
| KEEN012 | A leftover `uses allocator`: the message gives the fix, an allocator parameter (`ref TArena arena` where `TArena : struct, IArena`) |

Use after move, implicit copies and leaks are Patina's (PAT002, PAT010, PAT001) and show up at `.ks` locations.

## How .NET types fit

design.md ("How .NET types fit the ownership model") keeps BCL special cases to a minimum: ordinary .NET code keeps its
C# meaning, and a few existing .NET concepts are read as ownership or borrowing.

| design.md | Milestone 2 |
| --- | --- |
| `IDisposable` is drop | Phase 2. A `.ks` local or field whose type implements `IDisposable` and whose value the code created (`new`, or a call returning an owned value) is owned, like a Patina `[Owned]` type: dropped at scope end, moved with `move`. Disposable parameters borrow. `using var x = ...` still compiles; KEEN008 (info) says the `using` is redundant |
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
3. **Phase 3, owned classes from a scope allocator** (done, Dec 2026, both backings; see [Phase 3 as built](#phase-3-as-built)):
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
   - Exit: `binarytrees.ks` compiles with `Arena` and, changing that one line, with `NativeArena`; its output matches
     `expected/`; and `run-hyperfine.ps1` times the compiler's output next to the hand-lowered programs and Rust.

## Not in milestone 2

Struct closures and LINQ-style iterators (milestone 3), owned collections beyond arrays (milestone 3), `in string`
borrows (milestone 3), `shared class`, aliasing-XOR-mutability and disjoint-borrow checks beyond
what Patina does today, owned classes from an `ObjectPool` outside an arena scope, and IDE support (milestone 5).

## Phase 1 as built

Phase 1 is in `src/KeenSharp.Compiler`, `src/KeenSharp.Compiler.Cli`, `src/KeenSharp.Build`, `samples/Keen.Samples` and
`tests/KeenSharp.Compiler.Tests`.

### Using it

- **Build:** `.ks` files in a project that imports `KeenSharp.Build.targets` are `KeenCompile` items (all `**/*.ks`;
  `EnableDefaultKeenCompileItems=false` turns the glob off). The `KeenSharpCompile` target runs after `BeforeCompile`
  (so the SDK's own generated `Compile` items, such as global usings, are bound too), is incremental (`.ks` files,
  the other `Compile` items, `@(ReferencePath)`, the compiler and the options are its inputs), and writes
  `$(IntermediateOutputPath)keen\<name>.ks.cs`, which joins `Compile` and `FileWrites`. `KeenSharpCompilerPath`
  points at `keensharp.dll` (in this repo, `Directory.Build.targets` points it at `src/KeenSharp.Compiler.Cli` and adds
  a build-order reference to it for projects that have `.ks` files).
- **CLI:** `keensharp compile --out <dir> [--ref <dll>]... [--refs-file <list>] [--cs <file>]... [--cs-file <list>]
  [--lang-version <v>] [--define <A;B>] [--nullable <setting>] [--unsafe] [@<response file>] <file.ks>...`. Errors
  print as `file(line,col): error KEEN0xx: message`; exit code 0, 1 (Keen# errors, nothing written) or 2 (usage).
  `.ks` file names must be unique in a project (KEEN000 otherwise).

### How the rules came out

| Rule | `.ks` | Lowered |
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

- **Output files are `*.ks.cs`, not `*.g.cs`.** Roslyn treats `.g.cs` files (and `<auto-generated>` headers) as
  generated code, and Patina, like most analyzers, skips generated code: it would never check the lowered code.
- **Rule 1 lowers `move x` on a local or parameter to `Own.Move(ref x)`, not `Own.Take(ref x)`.** See
  [Patina interplay](#patina-interplay). Fields still use `Own.Take`, and so does rule 2.
- **Rule 3 covers by-value owned parameters too.** design.md says a by-value owned parameter takes ownership, so a
  `.ks` method's owned parameters get `[Owns]` and are dropped when the method returns. Borrowing is `in` or `ref`.
  An expression-bodied member with owned parameters becomes a block body.
- **Two more diagnostics, KEEN006 and KEEN007** (see [Patina interplay](#patina-interplay)).
- **Owned fields lose `readonly`**: dropping and `take` write them.
- **A hand-written `Dispose()` in a `.ks` class runs first**, like Rust's `Drop::drop`, and the compiler drops the
  fields after it (`try { body } finally { field drops }`). The compiler-written `Dispose` is `virtual` on an unsealed
  class; a `.ks` class derived from another overrides it and calls `base.Dispose()` last.
- **Several owned declarators in one statement** (`Res a = ..., b = ...;`) are split, so `a` is dropped even when
  `b`'s initializer throws. An owned local declared without an initializer starts as `default!`.
- **Rule 4 covers fields only.** Array elements are phase 2. Reassigning an owned *local* stays a plain assignment:
  Patina reports overwriting a live owned local (PAT001), and assigning after a `move` is fine.
- **`take this`/`move this`** is KEEN001 for now: consuming methods are phase 2.

### `#line` mapping

The lowered file uses classic `#line N "path.ks"` directives. Every token copied from the source carries its `.ks`
line and column, and the writer emits a directive only where a line would otherwise map wrong, padding a token that
had to move to its original column. So C# and Patina diagnostics land on the right `.ks` line, and on the right
column for lines the lowering did not rewrite. Sequence points and stack traces show `.ks` lines (tested). The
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
4. **Generated code is skipped** (above): the reason for `*.ks.cs`.

Checked and fine: an implicit copy `var b = a;` is PAT010 at the `.ks` line (since Patina 1.3.0, also PAT002 at the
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
- Owned structs, owned arrays, allocators, `new` resolution and consuming methods (phase 2). A `.ks` struct is plain
  C#.
- A partial owned class split across files gets its `Dispose` in its first declaration, and drops the owned fields of
  its `.ks` parts only.
- `move`/`take` are keywords only before an identifier or `this`: a type named `move` used in
  a declaration (`move x;`) would be misread.

## Phase 2 as built

Phase 2 is in `src/KeenSharp.Compiler` (the desugarer, `OwnershipFacts`, and `Lowerer.Phase2.cs` next to the phase 1
rules), `src/KeenSharp.Core` (`OwnedArray<T>`, `OwnerArray<T>`, `Pool<T>.New(int)`), `samples/Keen.Samples`
(`Builder.ks`, `Router.ks`), `spike/CellBuffer.Keen`, and the tests in `tests/KeenSharp.Compiler.Tests`
(`Phase2LoweringTests` and additions to the desugar, shape and diagnostic tests), `tests/KeenSharp.Core.Tests`
(`OwnedArrayTests`) and `tests/CellBuffer.Tests`.

### The terminal port

`spike/CellBuffer.Keen/KeenTerminal.ks` is `CellBuffer.Pooled`'s `PooledTerminal` line for line, with no hand-written
`Dispose` call. What the C# version did by hand and the Keen# version leaves to the compiler:

| `PooledTerminal.cs` (hand-written) | `KeenTerminal.ks` |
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

| Rule | `.ks` | Lowered |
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
| 10 | `[Consuming] public Request Build() => new Request(take _body);` | `[Consuming] public Request Build() { try { return new Request(global::Patina.Own.Take(ref _body)); } finally { this.Dispose(); } }` |
| 10 | `var r = b.Build();` (`b` an owned local) | `var r = global::Patina.Own.Move(ref b).Build();` |
| 10 | `public B Url(string u) { _url = u; return this; }` | `[return: global::Patina.This] public B Url(string u) { _url = u; return this; }` |

`KeenSharp.Core` gained `OwnedArray<T>` (an `[Owned]` struct over a GC array or a `Pool<T>`
lease's buffer, with the lease's double-return guard; `Length`, a bounds-checked `ref` indexer, `Span`, `Memory`,
`AsSpan()`, `AsSpan(start)`, `AsSpan(start, length)`, `Slice` for ranges, a `Span<T>.Enumerator` for `foreach`;
`IMemoryOwner<T>`), `OwnerArray<T>` (the same over owned elements; `Dispose` drops each element with
`Drop.Replace(ref items[i], default!)`, a constrained call with no box), and `Pool<T>.New(int length)` /
`TryNew(int, out Lease<T>)`. The allocation analyzer lists `OwnedArray<T>` and `OwnerArray<T>` as recognized pools, so
it doesn't report them.

### Where phase 2 differs from the spec above, and why

- **Which `T[]` is owned.** A rank-1 `T[]` written in a `.ks` field, parameter, return type or property is an owned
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
- **Consuming methods are Patina's `[Consuming]` (since Patina 1.3.0).** As first built, `M(move this)` desugared to
  a trailing marker parameter (`global::__KeenThis __keenThis = default`), the builder steps were consuming methods that
  returned `this` behind a drop flag (`__keenKeep`), and a call needed `move` on its receiver (KEEN004). design.md now
  writes the attribute instead, and Patina 1.3.0 checks it: the call moves the receiver (a later use is PAT002,
  "consumed by 'Build()'" when written by hand), a borrowed receiver is PAT028, and the method must discharge `this`
  (PAT001). So the marker, the drop flag and KEEN004 are gone; `move this` in a parameter list is KEEN001, naming the
  attribute ("'move this' was replaced by the [Consuming] attribute: write '[Consuming] public R Build()'"). The
  compiler recognizes the attribute the way Patina does: on the method, a method it overrides, or an interface method
  it implements. On a type that isn't owned, the compiler writes no drop (Patina reports the attribute there, PAT027).
- **The call moves the receiver with a clearing move.** Patina moves `b` for `b.Build()` but doesn't clear it, so the
  drop at the end of `b`'s scope would be PAT002 and, at run time, a second `Dispose`. The lowering writes
  `Own.Move(ref b).Build()` for an owned local or parameter; `(move b).Build()` lowers to the same. Patina's message
  for a later use is then "used after it was moved" rather than "consumed by 'Build()'".
- **`[return: This]` is inferred, on classes only.** The fluent steps are plain methods that return `this`; Patina needs
  `[return: This]` to treat `b.Url(u);` as a borrow of `b` and `new B().Url(u).Build()` as one owner flowing through the
  chain. The compiler emits it on a non-abstract instance method of a `.ks` class whose every return is `this` (in
  parentheses or a cast too; returns inside lambdas and local functions don't count), returning the class, a base class
  or an interface of it, and not async. A struct's `return this` is a copy, not the receiver, so structs don't get it.
- **Disposable parameters borrow.** design.md says a by-value parameter of an owned type takes ownership; for the
  `IDisposable` rule that would close every `Stream` or `Socket` passed to a `.ks` method (Router's `Pump(Socket)`).
  So a value is owned by the `IDisposable` rule only where the code creates it: a local initialized by `new` or a call
  (not a variable, field or property read), or a field of a `.ks` owned type that some assignment in the type gives a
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
4. **Consuming methods** (since Patina 1.3.0, `[Consuming]`). `b.Build()` and `(move b).Build()` both lower to
   `Own.Move(ref b).Build()`, so a later use of `b` is PAT002 at the `.ks` line and `b`'s own drop is quiet. Inside the
   method, Patina treats `this` like an `[Owns]` parameter; the compiler's `this.Dispose()` in the `finally` releases it
   on every path, so PAT001 is quiet, also when the body took some fields first. A call on an `in` parameter is PAT028
   at the `.ks` line. A fluent chain on a temporary, with the inferred `[return: This]` on its steps, is quiet.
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

## Phase 3 as built

Phase 3 is in `src/KeenSharp.Compiler` (`Allocators.cs`, where `new` finds an allocator; the arena-class facts in
`OwnershipFacts`; `Lowerer.Phase3.cs` for the managed backing, `uses allocator` and hoisting; `Lowerer.Native.cs` for
the native backing), `src/KeenSharp.Core` (`Arena.NewObject<T>()`, `IArenaObject<T>`, `IObjectAllocator`),
`benchmarks/BinaryTrees/BinaryTrees.Keen` and `BinaryTrees.KeenNative`, and the tests in
`tests/KeenSharp.Compiler.Tests` (`Phase3LoweringTests`, and desugar tests for `uses allocator` and `new(x) C(...)`),
`tests/KeenSharp.Core.Tests` (`ArenaObjectTests`) and `tests/BinaryTrees.Tests`.

### binarytrees.ks

`benchmarks/BinaryTrees/binarytrees.ks` compiles with both backings. `BinaryTrees.Keen` builds it as written
(`using new Arena()`); `BinaryTrees.KeenNative` builds the same file with `global using Arena =
KeenSharp.Native.NativeArena;` in its harness, which is the one-line switch to `using new NativeArena()` made as a
build setting (a using alias wins over the `KeenSharp.Arena` the file imports). Both print `expected/n10.txt` with 1, 3,
4 and 8 workers, and the closed form at n = 14 and n < 6 (`tests/BinaryTrees.Tests`). The managed worker allocates
only while its arena grows to the largest tree, and the native worker allocates nothing. The lowered code is
`PooledGC`'s and `NoGC`'s structure: one arena per worker, hoisted out of both loops, reset after every tree, and
`BottomUpTree` taking it as a `ref` parameter. Benchmarks: [the binary-trees README](../benchmarks/BinaryTrees/README.md#results-depth-21).

Changes to the `.ks` file: `Main` became `Main(args) => Run(n, workers: 4, Console.Out)`, so the harness (BenchHost:
`--workers`, `\n` line endings, `--stats`) and the tests can call `Run`; `Worker` is `internal` for the allocation
tests; and the workers run under `Parallel.For` instead of `Task.Run` plus `Task.WaitAll`. The last is a language
gap, not harness plumbing: the `Task.Run` lambdas borrow the owned `checks` array, and Patina can't see that
`Task.WaitAll` joins them before `checks` is dropped (PAT021); `Task.WaitAll(tasks)` also doesn't bind once `tasks` is
an `OwnedArray<Task>`. `Parallel.For` returns when every worker has, so the borrow is scoped to the call.

### How the rules came out

| `.ks` | Lowered with `Arena` | Lowered with `NativeArena` |
| --- | --- | --- |
| `class TreeNode { TreeNode? left, right; ... }` | `class TreeNode : global::KeenSharp.IArenaObject<global::N.TreeNode>`, plus a blank constructor for the arena, `__KeenInit` and `__KeenNew` (below); not `[Owned]`, no `Dispose` | `unsafe struct TreeNode { TreeNode* left, right; ... }`, constructors replaced by `__KeenInit` and `__KeenNew` |
| `public TreeNode(TreeNode? l, TreeNode? r) { left = l; right = r; }` | kept, and `private TreeNode __KeenInit(TreeNode? l, TreeNode? r) { left = l; right = r; return this; }` | `private void __KeenInit(TreeNode* l, TreeNode* r) { left = l; right = r; }` |
| | `static TreeNode __KeenNew<__TKeenAlloc>(ref __TKeenAlloc __keenAlloc, ...) where __TKeenAlloc : struct, IObjectAllocator => __keenAlloc.NewObject<TreeNode>().__KeenInit(...)` | `static TreeNode* __KeenNew<__TKeenAlloc>(ref __TKeenAlloc __keenAlloc, ...) where __TKeenAlloc : struct, IAllocator { var p = Allocator.New<TreeNode, __TKeenAlloc>(ref __keenAlloc); p->__KeenInit(...); return p; }` |
| `new TreeNode(a, b)` (an arena in scope) | `global::N.TreeNode.__KeenNew(ref __keenAlloc0, a, b)` | the same |
| `static TreeNode BottomUpTree(int d) uses allocator` | `static TreeNode BottomUpTree<__TKeenAlloc>(ref __TKeenAlloc __keenAlloc, int d) where __TKeenAlloc : struct, global::KeenSharp.IObjectAllocator` | `static TreeNode* BottomUpTree<...>(...) where __TKeenAlloc : struct, global::KeenSharp.Native.IAllocator` |
| `TreeNode.BottomUpTree(d)` | `TreeNode.BottomUpTree(ref __keenAlloc0, d)` (the innermost allocator) | the same |
| `left is null ? 1 : 1 + left.ItemCheck() + right!.ItemCheck()` | unchanged | `left == null ? 1 : 1 + left->ItemCheck() + right->ItemCheck()` |
| `for (...) { using new Arena(); body }` | `var __keenAlloc0 = new Arena(); try { for (...) { try { body } finally { __keenAlloc0.Reset(); } } } finally { __keenAlloc0.Dispose(); }` | the same, with a `NativeArena` |
| `new(scratch) Node(1)` | `global::N.Node.__KeenNew(ref scratch, 1)` | the same |

`KeenSharp.Core` gained `Arena.NewObject<T>() where T : class, IArenaObject<T>`: the arena keeps a list of reusable
objects per class beside its byte chunks (each class gets a process-wide slot number), creates objects with `T.CreateForArena()`
only while it grows, and makes them all available again at `Reset()`; after warm-up a build-and-reset cycle allocates
nothing. `IArenaObject<TSelf>` (`static abstract TSelf CreateForArena()`) and the `ArenaObjectTag` parameter of the blank
constructor are what the compiler writes against; `IObjectAllocator` is what the hidden allocator is constrained to.
`Arena` implements it. KeenSharp.Native was unchanged: the native lowering uses `Allocator.New<T, TAlloc>` and
`IAllocator` as `NoGC` does.

### Decisions

- **Drop elision is decided per type, not per allocation site.** An owned `.ks` class is an *arena class* when some
  `new` of it has an allocator serving objects in scope (or an arena class owns it through a field) and its drop does
  nothing: no `Dispose`, no allocator, no owned array or resource, only fields of other arena classes or of types that
  aren't owned. Then no value of the class is dropped, wherever it came from: values from an arena are freed with the
  arena, and a value from plain `new` with no arena in scope is a GC object whose drop would have done nothing anyway.
  Tracking it per site would need an analysis of where each value came from through returns, fields, parameters and
  `uses allocator` calls, plus either a runtime flag per object or two lowerings of the class. The per-type rule gives
  the hand lowering exactly: the class is not `[Owned]` or `IDisposable` and has no drops, and there are no drops of
  its locals or parameters.
- **An owned class whose drop does something isn't served by an arena:** with `using new Arena()` in scope it still
  comes from the heap and is dropped as before, because an arena never runs drops (Rust's bumpalo leaks them instead).
  Only an explicit `new(arena) C()` of such a class is an error (KEEN010). This also covers design.md's "typed
  allocator beats a catch-all": `Pool<T>` serves arrays and `Arena` serves objects, so they never compete.
- **How `Arena` serves classes:** the scope's one `Arena` holds a typed object list per class (above), rather than
  one `ObjectArena<C>` per class next to it as the hand lowering does. A `uses allocator` callee then needs one hidden
  parameter, whatever classes it and its callees allocate, and the arena's `Reset`/`Dispose` covers them all.
- **Constructors on reused objects.** `__KeenInit` first resets every field (and settable auto-property) to its
  initializer or `default`, except those the constructor sets in its leading statements `this.f = value;` whose value
  doesn't read the object (so `TreeNode` resets nothing). Then the body runs, `return;` becomes `return this;`, and a
  `: this(...)` constructor calls the other `__KeenInit` first. Instance fields of an arena class lose `readonly`.
  `__KeenNew` is a static method so the arguments are evaluated before the object is taken, as `new` does. The native
  blocks come zeroed, so native `__KeenInit` runs only the field initializers and the body.
- **`uses allocator`** desugars to `[global::__KeenUsesAllocator]` on the method (removed again when lowering). The
  lowering adds the hidden type parameter last and `ref __TKeenAlloc __keenAlloc` first (after `this` on an extension
  method). The caller's allocator sits between the method's blocks and its class in the resolution order: an
  explicit `new(x)`, then the innermost block allocator, then the caller's allocator, then class allocators. A local
  function is its own method (the block search stops there), and a lambda can't reach its method's hidden `ref`
  parameter. The constraint is `IObjectAllocator`, or `KeenSharp.Native.IAllocator` when the method's callers give
  it a `NativeArena`.
- **Hoisting** applies to an unnamed block allocator with a public `Reset()` (`Arena`, `NativeArena`) that is the first
  statement of a loop body. It moves before the outermost enclosing loop of the same function whose body doesn't
  declare a local its initializer uses (`using new Arena(64 * depth)` stays inside the `depth` loop), and the rest of
  the body runs in `try { } finally { Reset(); }`, so `continue`, `break` and exceptions reset it too. Named allocators
  aren't hoisted: code may reset or pass them itself.
- **Native classes are per type too.** A class allocated from a `NativeArena`, directly or in a `uses allocator` method
  that its callers give one (the backings each such method is given are a fixpoint over the call graph), becomes a
  struct. Then every `new` of it needs a `NativeArena` (KEEN010 otherwise), and it can't also come from an `Arena`.
  Only `NativeArena` serves objects: it zeroes its blocks and frees them all at once, while `NativeHeap` frees
  individually and would need per-object drops. Once a compilation has a native class, every top-level type in its
  `.ks` files is `unsafe`.
- **Build:** a project whose `.ks` files are outside its folder sets `KeenSharpHasKeenSources` so
  `Directory.Build.targets` turns the Keen# compiler on (BinaryTrees.Keen lists `..\binarytrees.ks` as a
  `KeenCompile` item).

### Patina interplay

1. **Arena classes are not tracked.** They aren't `[Owned]`, so Patina has nothing to say about them, with no false
   positives and no checks either: `move` of an arena-class variable doesn't clear it, a use after `move` isn't
   reported, and handing one to a new owner needs no `move` (binarytrees.ks's `this.left = left;` compiles, where an
   owned class would get KEEN006). `Arena.NewObject<T>()` is an instance method with no `[return: AllocatedFrom]`, so
   its result is a borrow of the arena.
2. **The hidden allocator is a generic `ref` parameter**, which Patina accepts for an `[Owned]` type argument (`Arena`
   and `NativeArena` are owned): a generic method that takes its type parameter only by reference doesn't copy it, so
   there is no PAT026.
3. **Hoisted arenas** are ordinary owned locals, disposed in a `finally`; `Reset()` is `[InvalidatesBorrows]`.
4. **Borrows across threads (PAT021).** Lambdas given to `Task.Run` that borrow an owned local are reported when the
   local is dropped, even after `Task.WaitAll` on those tasks. That is right in general and the reason binarytrees.ks
   uses `Parallel.For`. A Patina change that would help: treat waiting on the tasks (`Task.WaitAll`, `await
   Task.WhenAll`) as the end of the lambdas' borrows.
5. **Native handles** are raw pointers, which Patina tracks only from `NativeMemory.Alloc` and the like;
   `Allocator.New<T, TAlloc>` hands out blocks the arena owns, as in `NoGC`. Quiet.

No lowered file needs a pragma; the solution builds with 0 warnings under strict Patina.

### Not handled in phase 3

- **Lifetimes.** Nothing checks that a value from an arena doesn't outlive it (design.md's lifetime rules): returning a
  node from the block that owns its arena, or storing it somewhere longer-lived, compiles. With `Arena` the object is
  then reused by the next allocation (a stale reference sees someone else's fields); with `NativeArena` it is a dangling
  pointer into freed or reused native memory. This is the largest gap before arena classes are safe. (Closed by
  [Arena regions](#arena-regions-after-phase-3): PAT032 and the debug generation check.)
- **Arena classes** can't have a base class (other than `object`) or derived classes, be abstract, have a primary
  constructor, a get-only or `init` auto-property, a field-like event or a `Dispose`, or own anything that needs a drop.
  Each of these makes the class an ordinary owned class (heap-allocated in an arena scope; KEEN010 for `new(arena)`).
  `new C(...) { X = 1 }` with an object initializer comes from the heap (KEEN010 for a native class).
- **Native classes** can't be generic. On a handle only member access, `is null`, `is not null`, `==`/`!=`, `!` and
  passing it around work: `?.`, `??`, other patterns, interfaces, virtual methods and `return this` from a fluent method
  are not lowered. A handle can't be a generic type argument (`List<TreeNode*>` is C#'s CS0306), can't be used in
  `async` methods or iterators, and C# files can't use a `.ks` native class. Dropping is never needed: only
  `NativeArena` serves native classes.
- **`uses allocator`** isn't supported on constructors, lambdas, or methods used as method groups (delegates). Virtual,
  abstract and interface methods get the generic hidden parameter like any other, untested. A method whose callers
  give it both an `Arena` and a `NativeArena` is KEEN010.
- Hoisting is only for the first statement of a loop body, and only for unnamed allocators.
- **Performance:** the compiled native program is 10–14% slower than the hand-written `NoGC`, and the cause is the
  generic hidden allocator parameter (bisected in [the binary-trees README](../benchmarks/BinaryTrees/README.md#results-depth-21)).
  Passing the concrete allocator type when every caller gives a `uses allocator` method the same one would close it.
  The managed output is within noise of `PooledGC`.
- Owned arrays still don't convert to `T[]` or spans, so `Task.WaitAll(tasks)` on an `OwnedArray<Task>` doesn't bind
  (write `tasks.AsSpan()`).

## Arena regions (after phase 3)

Dec 14, 2026. Phase 3 left arena objects unchecked: a node could outlive its arena. This pass closes that gap with
design.md's "Arena objects and their regions": arena objects can be shared freely, but they can't leave their arena.
The rule is Patina's (1.4.1, PAT032-PAT035), checked on the lowered C#; Keen# writes the attributes it needs. Code:
`src/KeenSharp.Compiler/Regions.cs` (parameter inference), the attribute emission in `Lowerer.cs`, `Lowerer.Phase3.cs`
and `Lowerer.Native.cs`, `src/KeenSharp.Core/ArenaGeneration.cs` and the generation hooks in `Arena`, `NativeArena` and
`Allocator`; tests in `tests/KeenSharp.Compiler.Tests` (`RegionTests`, `ArenaCheckTests`), `tests/KeenSharp.Core.Tests`
and `tests/KeenSharp.Native.Tests` (`ArenaGenerationTests`).

### What Patina checks, and what Keen# writes

| Fact | Patina 1.4 | Keen# writes it on |
| --- | --- | --- |
| Values of this type live in an arena's region | `[ArenaObject]` | every arena class (managed) and native class (the struct; its `C*` handles are the values) |
| The result lives in the region of the receiver or a named argument | `[return: RegionOf]`, `[return: RegionOf(nameof(x))]` | `Arena.NewObject<T>()` and `IObjectAllocator.NewObject<T>()` (receiver), `Allocator.New<T, TAlloc>(ref allocator)`, every `__KeenNew` and every `uses allocator` method that returns a value (`"__keenAlloc"`) |
| The parameter only borrows its argument | `[Borrowed]` (now checked for arena objects), manifest `borrowed=` | inferred, per `.ks` method and constructor |
| The parameter may be kept in the receiver, or in an object from another argument's region | `[StoredIn]`, `[StoredIn(nameof(x))]` | inferred; `__KeenNew` turns a constructor's `[StoredIn]` into `[StoredIn("__keenAlloc")]` |

Patina gives every arena-object value a region: the block that owns its arena (an owned arena local's block, or the
`try` block whose `finally` resets it, which is what hoisting produces), the instance's lifetime for a class-scoped
arena, or the caller's region for a parameter. Regions nest as their blocks do, and every caller region contains every
block region. PAT032 reports a value stored in a static, a heap object or an object from an outer region, returned past
its region, passed to a parameter that isn't `[Borrowed]` (or `[StoredIn]` a holder it outlives), or captured by a lambda
that may run later (`Task.Run`, `StartNew`, a thread, an event, a field, an unannotated delegate parameter). PAT033
reports a caller-region value used after an `await` in an async method. The built-in manifest marks
`Parallel.For`/`ForEach`/`Invoke`, `List<T>.ForEach` and `Array.ForEach` delegate parameters `borrowed`. Messages name
the arena by its `.ks` line: "'child' belongs to the arena declared on line 26 and can't be passed to 'node' of
'TreeNode.SetLeft', which keeps it in an object from the arena declared on line 23, which may outlive it".

**Inference** (`RegionInference`): a parameter of an arena class (or a delegate type) is `[Borrowed]` when every use of
it, and of locals assigned from it, is a member access, a call on it, a comparison, a return, or an argument to a
parameter that borrows (a `.ks` parameter inferred so, a declared `[Borrowed]`, or the BCL list above); a lambda using it
must itself go to such a parameter. Stored only in a field of `this` (or passed to a `[StoredIn]` parameter on `this`),
it is `[StoredIn]`; stored only in another parameter's object, `[StoredIn(nameof(other))]`; kept by `new C(p)` served by
the caller's allocator, `[StoredIn("__keenAlloc")]`. Anything else escapes and gets no attribute, so passing an arena
object to it is PAT032 at the call. Calls between `.ks` methods are solved to a fixed point from "borrowed". Patina
checks the result, so an inference bug shows up as a Patina error, not a silent hole.

### Decisions

- **Arena objects are shared, not owned** (decision 1). KEEN010 already guarantees an arena class has no real drop, so
  aliasing can't double-free or leak. `var b = a;`, the same child under two parents, and `move` all compile; a use
  after `move` isn't reported for them (`RegionTests.Arena_Objects_Are_Shared_Freely...`). Their one rule is the region.
- **The rule lives in Patina.** Everything it needs is in the lowered C# once the attributes are there: owned arena
  locals and their `try`/`finally`, hidden allocator parameters, calls, lambdas and awaits. So Keen# adds no KEEN rule
  in this pass; its job is the inference and the attributes, which C# callers of a Keen# library see too.
- **A class-scoped arena's objects can't be returned** (design.md's lifetime table): `Factory.Make()` returning a
  node from the factory's own arena is PAT032. The phase 3 test that did so now returns the node's value.
- **`new(heap)`** is design.md's override, now implemented minimally: `new(heap) C(args)` and `new(heap) T[n]` allocate
  from the GC heap whatever allocator is in scope. It is what the PAT032 messages suggest for copying out of an arena.
  `heap` is contextual inside `new(...)`. A native class can't come from the heap (KEEN010).
- **Quick fixes.** Patina's code fix for PAT032 marks the parameter `[Borrowed]` when it is declared in source. The
  other fixes are in the message: give a task its own arena (`Task.Run(() => { using new Arena(); ... })`), or copy to
  the heap with `new(heap)`. They aren't mechanical, and Keen# has no IDE code fixes yet (milestone 5).

### The debug generation check

Patina's rule is static; under it is a run-time net for what it can't see. Every `Reset()` and `Dispose()` of an
`Arena` or `NativeArena` starts a new generation (`ArenaGeneration`, a slot in a process-wide table that an arena takes
only when a check first asks). With `KeenSharpArenaChecks` on, which is the default in the Debug configuration:

| | Managed arena class | Native class |
| --- | --- | --- |
| Where the generation is kept | a field, `ArenaGeneration __keenGeneration`, set by `__KeenNew` (`NewObject<C>().__KeenStamp(alloc.Generation)`) | a header word before the struct: `Allocator.NewWithGeneration<C, TAlloc>` |
| The check | every member access through a reference (not `this`): `left.ItemCheck()` → `C.__KeenLive(left).ItemCheck()` | `left->ItemCheck()` → `C.__KeenLive(left)->ItemCheck()` |
| On a stale reference | `StaleArenaObjectException`: "This TreeNode came from an arena that has been reset or disposed since: it was allocated in generation 3, and the arena is at generation 4. ..." | the same |

Release (and Debug with `<KeenSharpArenaChecks>false</KeenSharpArenaChecks>`) lowers exactly as before: no field, no
header, no check. Verified on the lowered binarytrees and in the compiled Release assemblies, which contain none of
`__keenGeneration`, `__KeenLive`, `__KeenStamp` or `NewWithGeneration` (Debug's contain them), and by
`ArenaCheckTests.Without_The_Option_There_Is_No_Field_Header_Or_Check`. The check catches a stale access until the
memory is handed out again: an arena reuses its objects and blocks after a reset, and a reused object carries the new
generation. The CLI option is `keensharp compile --arena-checks`.

### binarytrees

`binarytrees.ks` is unchanged and compiles clean: `TreeNode`'s constructor parameters are `[StoredIn]`,
`BottomUpTree` is `[return: RegionOf("__keenAlloc")]`, and the workers stay under `Parallel.For`. Parallel.For's lambdas
were never reported (PAT021 is for delegates handed to something that runs them later, and `Parallel.For` isn't one);
with the manifest entries they may now capture arena objects too. `Task.Run` plus `Task.WaitAll` is still PAT021 for
the owned `checks` array, and would be PAT032 for an arena object: Patina doesn't yet treat waiting for the tasks in
the same block as the end of their lambdas' borrows. That is a planned Patina addition (structured concurrency).
Release timings are unchanged within noise ([the binary-trees README](../benchmarks/BinaryTrees/README.md#results-depth-21)).

### Not handled yet

- **Use after an explicit `Reset()`** of a named arena in the same block (`scratch.Reset(); node.Sum();`): the region is
  lexical, so Patina doesn't see it (design.md wants it reported). The debug check catches it
  (`ArenaCheckTests.A_Managed_Arena_Object_Used_After_A_Reset_Throws`). (Closed by PAT035; see
  [Explicit allocators](#explicit-allocators-after-arena-regions).)
- **An arena object stored into another parameter's object from inside an arena class** (`child.parent = this`) is
  PAT032: two caller regions are unrelated unless `[StoredIn]` says so, and inference only infers it for a parameter
  stored into another, not for `this`.
- **Delegate invocation** (`f(node)` on a delegate parameter) is treated as a borrow; a lambda's parameters are checked
  as borrows inside it, but a method group from elsewhere isn't.
- **Structured concurrency** (tasks started and waited for in one block) and a `Send`/`Sync`-style thread check.
- Conditional access (`node?.M()`) is not checked by the debug check.

## Explicit allocators (after arena regions)

Dec 14, 2026. Scope routing made allocations look the same while meaning different things: a plain `new` went to
whatever `using new` was in scope, which needed a resolution order, named vs unnamed allocator rules, class-scoped
allocators and a hidden `uses allocator` parameter. Now every allocation says where its memory comes from, and the only
implicit thing is drops. design.md, "Allocators", is the spec; this records how it was built.

### The language

| Before | Now |
| --- | --- |
| `using new Arena();` then `new TreeNode(...)` | `var arena = new Arena();` then `new(arena) TreeNode(...)` |
| `using new Pool<byte>(...);` in a class body, `new byte[n]` | `private Pool<byte> _pool = new(...);`, `new(_pool) byte[n]` |
| `static TreeNode BottomUpTree(int d) uses allocator` | `static TreeNode BottomUpTree<TArena>(ref TArena arena, int d) where TArena : struct, IArena` |
| `new(heap) Node()` | `new Node()`: plain `new` is always the GC heap |
| A span from a pool: not supported | `Span<byte> buf = new(pool) byte[n];`, returned at the end of the block |
| Objects from a pool: not supported | `new(InstancePool<Message>.Shared) Message(...)`: owned, returned when dropped |

Leftovers are errors whose message is the fix: KEEN011 for `using new` (and `using A name` in a type body), KEEN012 for
`uses allocator`, KEEN001 for `new(heap)`. KEEN005 and KEEN009 are retired. The desugarer turns each leftover into
something that binds (a plain local or field; the two words removed), so the rest of the file still reports normally.

### How the rules came out

- **Allocators are owned values.** An allocator local is an owned local (dropped in reverse declaration order, so after
  what came from it); an allocator field is an owned field, dropped after the other owned fields; a static allocator
  field is `[Owns]` and lives for the app (`Pools.Bodies`). `using var` on one is C#'s using, with KEEN008's info.
- **Arena classes** are decided from `new(arena) C(...)` sites only. An arena type parameter's backing is solved over
  the calls that instantiate its method (inferred type arguments, through callers that pass their own type parameter
  on), so `BottomUpTree<TArena>` makes `TreeNode` an object when every caller passes an `Arena` and a native struct when
  every caller passes a `NativeArena`; both in one compilation is KEEN010, as before. `__KeenNew` is constrained to
  `IArena` for both representations: managed calls `NewObject<C>()`, native calls
  `KeenSharp.Native.Allocator.NewObject<C, TArena>` (`IArena.New<C>()`), or `NewObjectWithGeneration` in Debug.
- **Pooled classes.** `new(pool) C(...)` from an `InstancePool<C>` (or an `IInstancePool<C>` parameter) makes `C` a
  pooled class: still owned and move-checked, with `IPoolObject<C>`, a blank constructor, the pool it came from in a
  field, and `__KeenInit`/`__KeenNew` as an arena class has. Its compiler-written drop drops the owned fields (or runs
  the hand-written `Dispose` first) and then calls `InstancePool<C>.ReturnToPool(this)`, which does nothing for an
  object from the heap. A class is pooled or an arena class, not both (KEEN010).
- **Spans from pools.** `Span<T> buf = new(pool) T[n];` lowers to `scoped Span<T> buf = pool.Rent(n, out var
  __keenBufN);` with `pool.Return(__keenBufN);` in a `finally` around the rest of the block. It works for `Pool<T>`,
  `NativePool<T>` and `IBufferPool<T>` parameters, since `Rent`/`Return` are the interface. `scoped` makes returning
  the span a C# error. Elsewhere, `new(pool) T[n]` must be an owned array (`T[]`), or it is KEEN001 with the fix.
  `Span<T> s = new(arena) T[n];` is `arena.NewArray<T>(n)`.
- **Hoisting** now applies to a named arena local that starts a loop body, when every use of it in the body is
  `new(arena)`, a method call on it other than `Dispose`, or a `ref`/`in` argument. A `move`, a copy, an assignment or a
  lambda capture keeps it in place. The lowering is unchanged: one arena before the outermost loop its initializer
  allows, `Reset()` in a `finally` at the end of each iteration.
- **Regions.** An object's region is the scope of the arena named in `new(x)`: a local's block (or the hoisted `try`),
  an arena parameter's caller region, an arena field's instance. A method that returns an arena class and takes an
  arena gets `[return: RegionOf(nameof(arena))]` (and `RegionOf` for its arena-object parameters, which the default
  would have allowed), so a node from its arena parameter can be returned. A constructor parameter kept by
  `new(arena) C(p)` inside a method with an arena parameter is `[StoredIn(nameof(arena))]`.
- **Reset is a region boundary (Patina PAT035).** A local holding an arena object allocated from an arena local or
  parameter is reported when it is used after that arena's `Reset()` (an `[InvalidatesBorrows]` call) or `Dispose()`:
  later in the method with no new allocation into it in between, or earlier in a loop that runs the reset when the value
  comes from before the loop. A reset in a branch that only returns doesn't count. Collections that held arena objects
  aren't judged by it (PAT032 judges the store). The hoisted `finally` resets never trigger it, because the values are
  declared inside the loop.

### The library

| | Before | Now |
| --- | --- | --- |
| Arenas | `Arena : IObjectAllocator`; `NativeArena : IAllocator` | both `IArena` (`New<T>`, `NewArray<T>`, `NewObject<T>`, `Reset`, `Generation`); `NativeArena.NewObject<T>` throws |
| Objects per class | public `ObjectArena<T>` (`New()`, `Reset()`); `Arena`'s own `ArenaObjectList<T>` | internal `ObjectArena<T>`, the per-class list inside `Arena` |
| Buffer pools | `Pool<T>`, `NativePool<T>` with leases | also `IBufferPool<T>`: `Rent(n, out PoolToken)`, `Return(PoolToken)` |
| Object pools | none | `InstancePool<T>` with `.Shared`, `IInstancePool<T>`, `IPoolObject<T>` |
| Native class allocation | `Allocator.New<T, TAlloc>` / `NewWithGeneration` (header before) | `Allocator.NewObject<T, TArena>` / `NewObjectWithGeneration` (generation after the struct) |

`InstancePool<T>.Shared` keeps up to 8 objects per thread and a bounded store (64, or 16 per processor) behind a lock,
like `ArrayPool<T>.Shared`; a local `InstancePool<T>` is single-threaded. Both are bounded, and a full or dropped pool
lets the GC have what comes back. Making `ObjectArena<T>` internal doesn't change what an arena class may be: the
library already serves any class through `Arena.NewObject<T>`, but the compiler still requires an arena class to have no
base or derived class (its `__KeenInit` resets only its own fields), so class hierarchies in arenas remain a gap for the
JSON sample.

### binarytrees

`binarytrees.ks` has an arena per stretch tree, per long-lived tree and per worker iteration, and
`BottomUpTree<TArena>(ref TArena arena, int depth)` allocates with `new(arena) TreeNode(...)`. The worker's arena is
hoisted and reset per tree, as before. `BinaryTrees.KeenNative` still builds the same file with
`global using Arena = KeenSharp.Native.NativeArena;`. `PooledGC` allocates through `Arena.NewObject<TreeNode>()`.

Not remeasured yet: the binary-trees and terminal tables elsewhere predate this change. The native nodes now come
from `IArena.New<TreeNode>()` (a bump of a constant size) where `uses allocator` went through
`IAllocator.Allocate(size, alignment)` with a run-time alignment check, which may matter for the 10–14% gap measured
against `NoGC`; a full interleaved before/after run is still to do.

### Not handled

- The compiler doesn't accept a generic pool parameter for owned arrays (`T[] a = new(p) T[n]` with `p` an
  `IBufferPool<T>` parameter): a lease type per backing would be needed. Spans from it work.
- Native objects come only from arenas: there is no native object pool (a native class would need per-object drops).
- Hoisting still applies only to the first statement of a loop body.
- PAT035 follows locals only: an arena object kept in a field and used after its arena's `Reset()` is left to the debug
  check, and so is a `Reset()` inside a callee that was passed the arena by `ref`.
