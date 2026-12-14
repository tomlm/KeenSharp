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
.keen ──desugar──▶ marker C# ──bind (Roslyn)──▶ semantic model ──lower──▶ obj/keen/*.g.cs ──Csc──▶ IL ──verify
          (tokens, #line)              (+ .cs files, references)    (CSharpSyntaxRewriter)   (Patina runs here)
```

- **`src/KeenSharp.Compiler`** (net10.0 library): the desugarer, the binder setup, the lowering rewriter, and
  Keen#-specific diagnostics. Pure functions over text and a `CSharpCompilation`, so tests can run it in memory.
- **`src/KeenSharp.Compiler.Cli`** (`keensharp`): `keensharp compile <files.keen> --ref <...> --cs <...> --out <dir>`.
  It runs out of process, like `keensharp-verify`, so the Roslyn it loads never conflicts with the one hosting MSBuild.
- **Build integration** (`KeenSharp.Build.targets`): `.keen` files become `KeenCompile` items. Before `CoreCompile`,
  an incremental target runs `keensharp compile` with the project's references and other `.cs` files, writes
  `obj/<config>/keen/*.g.cs`, and adds them to `Compile`. `.cs` and `.keen` files share a project.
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

Use after move, implicit copies and leaks are Patina's (PAT002, PAT010, PAT001) and show up at `.keen` locations.

## Phases

1. **Phase 1, front end and owned classes:**
   - the compiler skeleton, CLI and build integration, with `#line` mapping;
   - `move`/`take`, owned classes, local drops, overwrite drops (rules 1–5), and `gc { }` with verifier support (rule 9);
   - samples: patterns #1, #2, #5, and a reduced Router/Frame without `using new`.
2. **Phase 2, structs, arrays and allocators:**
   - owned structs, owned arrays, allocator declarations and `new` resolution (rules 5–8), and consuming methods (rule 10);
   - samples: pattern #6 and the full Router/Frame;
   - the terminal port, `spike/CellBuffer.Keen`, with its tests and benchmarks.

## Not in milestone 2

Struct closures and LINQ-style iterators (milestone 3), owned collections beyond arrays (milestone 3), `shared class`,
aliasing-XOR-mutability checks beyond what Patina does today, owned classes from an `ObjectPool` (pooled `new C()`),
native-backed owned classes, and IDE support (milestone 5).
