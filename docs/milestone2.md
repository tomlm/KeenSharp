# Milestone 2: the `.keen` front end

Dec 14, 2026. The working spec for milestone 2 in [design.md](design.md): desugar `move`, `take`, `gc` and `using new`;
lower owned classes with compiler-written drops; resolve `new` by scope.

**Exit criterion:** the spike workload compiles from `.keen` source with no hand-written `Dispose` calls. Two proofs:

1. **Samples:** the Router/Frame example from design.md, and the patterns in [patterns.md](patterns.md) that milestone 2
   covers: #1 (RAII/drop), #2 (use after move), #5 (`take`), #6 (consuming builder).
2. **The terminal:** `CellBuffer.Pooled` rewritten as `.keen` (`spike/CellBuffer.Keen`). It passes the same behavior
   tests and differential fuzzer as the hand-written version, verifies at `PooledGC`, and benchmarks alongside it.

## Architecture

```text
.keen ──desugar──▶ marker C# ──bind (Roslyn)──▶ semantic model ──lower──▶ obj/keen/*.keen.cs ──Csc──▶ IL ──verify
          (tokens, #line)              (+ .cs files, references)    (CSharpSyntaxRewriter)   (Patina runs here)
```

- **`src/KeenSharp.Compiler`** (net10.0 library): the desugarer, the binder setup, the lowering rewriter, and
  Keen#-specific diagnostics. Pure functions over text and a `CSharpCompilation`, so tests can run it in memory.
- **`src/KeenSharp.Compiler.Cli`** (`keensharp`): `keensharp compile <files.keen> --ref <...> --cs <...> --out <dir>`.
  It runs out of process, like `keensharp-verify`, so the Roslyn it loads never conflicts with the one hosting MSBuild.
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
| `gc { ... }` | Statements that may allocate on the GC heap; declarations inside stay visible after the block. |
| `using new Pool<T>(...);` | An unnamed allocator. In a class body it belongs to each instance; in a block, to the rest of the block. It routes `new` for the types it serves. |
| `using Pool<T> name = new(...);` | The same, named, so code can talk to the allocator. |
| `new T[n]`, `new(x) T[n]` | Allocates from the nearest allocator that serves `T[]`, or from `x`. |
| `M(move this)` in a declaration | A consuming method: the receiver is dropped when the method returns, unless the method moved its fields out. |

## Lowering rules

The lowered C# is ordinary, readable C# that Patina strict and the verifier check.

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
   boxing). Both are new `KeenSharp.Core` structs over an array rented from `ArrayPool<T>.Shared` or a pool lease. They
   expose `Length`, a `ref` indexer, `Span` and `AsSpan(start, length)`, so typical array code reads the same.
7. **Allocator declarations:**
   - In a class body they become fields: `[Owns] private readonly Pool<T> __alloc0`, or the given name.
   - In a block they become locals, dropped at the end of the block (rule 3), after everything allocated from them.
8. **`new` resolution:** `new T[n]` with an allocator serving `T[]` in scope lowers to `alloc.New(n)`, wrapped as an
   owned array. Resolution order follows design.md: an explicit `new(x)`, then the innermost block allocator, then
   class allocators, otherwise the default. The default for owned arrays is `ArrayPool<T>.Shared`.
   - **Library change:** `Pool<T>.New(int length)` returns a lease of `length <= SlotLength` elements.
9. **`gc { ... }`** lowers to its statements between `global::KeenSharp.Gc.Begin();` and `global::KeenSharp.Gc.End();`.
   These are no-op inlined calls. The verifier exempts the IL between them, the block form of `[AllowGC]`, and counts
   each region as an `[AllowGC]` site.
10. **Consuming methods** (`move this`): the method body is wrapped in `try { ... } finally { this.Dispose(); }`. Fields
    the body moved out with `take` are already empty. A call site's receiver must be `move x` (lowered by rule 1) or a
    temporary.

## Keen# diagnostics (initial set)

| ID | When |
| --- | --- |
| KEEN001 | Syntax error in a Keen# form (for example `move` on an expression that isn't a variable or field) |
| KEEN002 | `take` on something other than a field |
| KEEN003 | `new T[n]` where no allocator serves `T[]` and the project's level forbids the default (none at `PooledGC`) |
| KEEN004 | A consuming method called on a receiver that is neither `move x` nor a temporary |
| KEEN005 | Two unnamed allocators serving the same type in one scope (design.md, "Named and unnamed allocators") |
| KEEN006 | An owned local or parameter handed to a new owner without `move`: an argument to an owning parameter, or a value stored in an owned field (added in phase 1, see [Patina interplay](#patina-interplay)) |
| KEEN007 | `move` into a parameter that only borrows: nothing would own the value (added in phase 1) |
| KEEN008 | Info: `using var` on a value Keen# already drops at scope end (phase 2) |
| KEEN009 | A `uses allocator` method called with no allocator in scope (phase 3) |

Use after move, implicit copies and leaks are Patina's (PAT002, PAT010, PAT001) and show up at `.keen` locations.

## Special-cased .NET types

design.md ("Special-cased .NET types") lists the .NET types Keen# treats specially, so ordinary C# keeps working and
`gc { }` stays rare. Milestone 2 takes the ones that need only the compiler and `KeenSharp.Core`; the rest need the
core library or struct closures and wait for milestone 3.

| design.md | Milestone 2 |
| --- | --- |
| `new T[n]` routed to the scope's allocator | Phase 2 (rule 8). Without an allocator: an owned array from `ArrayPool<T>.Shared` |
| `IDisposable`: an owned type's drop calls `Dispose()` | Phase 2. A `.keen` local or field whose type implements `IDisposable` and whose value the code created (`new`, or a call returning an owned value) is owned, like a Patina `[Owned]` type: dropped at scope end, moved with `move`. `using var x = ...` still compiles; KEEN008 (info) says the `using` is redundant |
| `Span<T>`/`ReadOnlySpan<T>` are borrows | Already true: they are `ref struct`s, and Patina checks spans from owned values (PAT002/PAT003 after a reset or a move). Nothing to lower |
| `IMemoryOwner<T>` and `Memory<T>` | Phase 2. `OwnedArray<T>` implements `IMemoryOwner<T>`; an `IMemoryOwner<T>` from C# is owned in `.keen` code (it is `IDisposable`, so the rule above covers it) |
| `params T[]` calls use a `params ReadOnlySpan<T>` overload | Already C# 13 overload resolution. The verifier reports the calls that still build an array (KS003) |
| `throw new X(...)` exempt | Already the verifier's behavior (KS001 allows an exception that flows straight to `throw`) |
| String `+`, interpolation and `KString` | Milestone 3 (core library) |
| `new List<T>()` and other BCL collections | Milestone 3 (owned collections) |
| Lambdas, `foreach` over interfaces, `async`, events | Milestone 3 (struct closures); the verifier reports them today |
| Boxing | The verifier reports it (KS002); the quick fix is IDE work (milestone 5) |

## Phases

1. **Phase 1, front end and owned classes** (done, Dec 2026; see [Phase 1 as built](#phase-1-as-built)):
   - the compiler skeleton, CLI and build integration, with `#line` mapping;
   - `move`/`take`, owned classes, local drops, overwrite drops (rules 1–5), and `gc { }` with verifier support (rule 9);
   - samples: patterns #1, #2, #5, and a reduced Router/Frame without `using new`.
2. **Phase 2, structs, arrays and allocators:**
   - owned structs, owned arrays, allocator declarations and `new` resolution (rules 5–8), and consuming methods (rule 10);
   - the milestone 2 rows of [Special-cased .NET types](#special-cased-net-types): `IDisposable` values as owned
     values with KEEN008, and `OwnedArray<T>` as an `IMemoryOwner<T>`;
   - samples: pattern #6 and the full Router/Frame;
   - the terminal port, `spike/CellBuffer.Keen`, with its tests and benchmarks.
3. **Phase 3, owned classes from a scope allocator** (the `binarytrees.keen` benchmark):
   - **`new C(...)` routed by scope.** With an arena in scope that serves class instances, `new C(args)` lowers to
     a constructor run on memory from the arena: `ObjectArena<C>`-style recycled instances at `PooledGC`, and at
     `NoGC` a struct-handle lowering of the class (the class becomes a struct; references become `C*` handles into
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
   - Exit: `binarytrees.keen` compiles at `PooledGC` and, with `NativeArena`, at `NoGC`; its output matches
     `expected/`; and `run-hyperfine.ps1` times the compiler's output next to the hand-lowered programs and Rust.

## Not in milestone 2

Struct closures and LINQ-style iterators (milestone 3), owned collections beyond arrays (milestone 3), `KString` and
scope-routed interpolation (milestone 3), `shared class`, aliasing-XOR-mutability and disjoint-borrow checks beyond
what Patina does today, owned classes from an `ObjectPool` outside an arena scope, and IDE support (milestone 5).

## Phase 1 as built

Phase 1 is in `src/KeenSharp.Compiler`, `src/KeenSharp.Compiler.Cli`, `src/KeenSharp.Build`, `samples/Keen.Samples` and
`tests/KeenSharp.Compiler.Tests`.

### Using it

- **Build:** `.keen` files in a project that sets `<KeenSharpVerifyLevel>` are `KeenCompile` items (all `**/*.keen`;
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
| 1 | `Keep(move a);` | `Keep(global::Patina.Own.Move(ref a));` (the file's own `Own`, below) |
| 1 | `var b = take this.f;` (or `move this.f`) | `var b = global::Patina.Own.Take(ref this.f);` |
| 2 | `return r;` (owned local or parameter) | `return global::Patina.Own.Take(ref r);` |
| 3 | `var a = new Res(); ...` | `var a = new Res(); try { ... } finally { a?.Dispose(); }` (struct: `a.Dispose();`) |
| 3 | `void Keep(Res r) { ... }` | `void Keep([global::Patina.Owns] Res r) { try { ... } finally { r?.Dispose(); } }` |
| 4 | `_value = move value;` | `global::KeenSharp.Drop.Replace(ref _value, global::Patina.Own.Move(ref value));` |
| 5 | `class Holder { Res _value; }` | `[global::Patina.Owned] class Holder : global::System.IDisposable { [global::Patina.Owns] Res _value; public virtual void Dispose() { global::Patina.Own.Take(ref this._value)?.Dispose(); } }` |
| 9 | `gc { var c = new HttpClient(); }` | `global::KeenSharp.Gc.Begin(); var c = new HttpClient(); global::KeenSharp.Gc.End();` |

`KeenSharp.Core` gained `Drop.Replace<[MoveSafe] T>([AllowNull, NotNullIfNotNull(nameof(value))] ref T slot, [Owns] T value)
where T : IDisposable?` (stores, then drops the old value through a constrained call; the verifier accepts it, no box)
and `Gc.Begin()`/`Gc.End()`. The verifier skips the IL between `Gc.Begin()` and `Gc.End()` and lists each region as an
`[AllowGC]` site.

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
- **An embedded `gc { }`** (`if (debug) gc { ... }`) keeps its braces, so the whole block stays under the `if`.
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
errors must still be reported. What phase 1 found, against Patina.NET 1.2.0:

1. **`Own.Take(ref x)` hides use after move.** Patina treats a variable after `Own.Take(ref x)` as unassigned
   (`OwnState.Unassigned`), so a later `x.Use()` is not reported at all: rule 1 as specified would lose PAT002, the
   pattern #2 error. (For a nullable class, the C# compiler's CS8602 fires instead; for a struct such as `Lease<T>`,
   nothing does.) `Own.Move(x)` gives PAT002, but does not clear `x`, so the drop at scope end would dispose a value
   that now belongs to someone else.
2. **A drop after a move is reported.** With `Own.Move`, the drop in the `finally` (`x?.Dispose()`, or any use of `x`,
   including `ref x`) is PAT002/PAT003: Patina has no state for "moved and cleared, so dropping it does nothing".

   **Workaround:** each lowered file that moves gets a `file`-local copy of `Patina.Own` (Patina recognizes its
   helpers by name, including user copies) with one extra overload, `Move<T>(ref T location)`, which returns the value
   and clears the variable. Patina sees an ordinary move, so a later use is PAT002 at the `.keen` line, and at run
   time the drop finds the variable empty. The drops sit between `#pragma warning disable/restore PAT002, PAT003`,
   which covers only those lines: uses elsewhere are still reported. The copy shadows `Patina.Own` in that file only,
   and implements Patina's other helpers the same way, so hand-written `Own.Take(...)` in `.keen` code still works.
   A file-scoped namespace in such a file becomes a block namespace (on the same lines) so the copy can follow it.
3. **An implicit transfer is silent.** Passing an owned local to an `[Owns]` parameter without `Own.Move`, or storing
   it with `Drop.Replace`, is a legal implicit move for Patina, but the lowered local still holds the value and would be
   dropped at scope end: two owners at run time. Keen# requires `move` there anyway (design.md), so the compiler
   reports it: **KEEN006**. The opposite, `move` into a parameter that only borrows, would empty the variable with no
   new owner (Patina counts it as an unverifiable transfer, PAT019 at Info): **KEEN007**.
4. **Generated code is skipped** (above): the reason for `*.keen.cs`.

Checked and fine: an implicit copy `var b = a;` is PAT010 at the `.keen` line, with nothing at the drop (the pragma);
a move inside a loop of a local declared outside it is PAT012; `Own.Take(ref this.f)?.Dispose()` in the compiler-written
`Dispose` satisfies PAT006; `Drop.Replace` builds in KeenSharp.Core under strict Patina; struct owned values
(`Lease<T>`) in locals, parameters and fields are quiet; the samples are quiet. PatinaStrict matters: PAT010 and
PAT003 are warnings by default.

**Patina changes that would remove the workaround** (not made here): a recognized clearing move, either an
`Own.Move(ref x)` overload in Patina.Annotations or a "taken" state after `Own.Take(ref x)` in which uses are PAT002 and
a null-conditional release or a struct `Dispose()` is not reported. With either, rule 1 could lower to Patina's own
helper and the pragmas could go.

### Not handled in phase 1

- Owned values held by `out var` declarations, pattern variables, `foreach` variables and `using` locals are left to
  C# and Patina (no compiler-written drop). Lambda parameters are not owned. Auto-properties of owned type are not
  dropped; use a field. Primary-constructor parameters are not owned.
- Owned structs, owned arrays, allocators, `new` resolution and consuming methods (phase 2). A `.keen` struct is plain
  C#.
- A partial owned class split across files gets its `Dispose` in its first declaration, and drops the owned fields of
  its `.keen` parts only.
- The `gc { }` exemption covers the method's own IL: a lambda declared in the block is a separate method and is
  checked.
- `move`/`take` are keywords only before an identifier or `this`, and `gc` only before `{`: a type named `move` used in
  a declaration (`move x;`) would be misread.
