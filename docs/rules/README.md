# KeenSharp verifier rules

`keensharp-verify` checks every method body of an assembly against the allocation level it declares, and fails
the build on violations. Members and types marked `[AllowGC]` are skipped, along with the compiler-generated code for
them (lambdas, local functions, iterator and async state machines), and every `[AllowGC]` site is listed in the
verifier's summary.

Keen#'s `gc { ... }` block is the statement-level form: it lowers to its statements between `KeenSharp.Gc.Begin()` and
`KeenSharp.Gc.End()`, and the verifier skips the IL between the two calls (nesting included). Each block is listed as
an `[AllowGC]` site, for example `[AllowGC] Keen.Samples.Router.Pump: gc { } block (Router.keen:78)`. A lambda
declared inside the block compiles to its own method and is not covered.

## Levels

| Level | Attribute | Promise | Rules |
| --- | --- | --- | --- |
| Pooled (default target) | `[assembly: PooledGC]` | No new GC allocations in steady state outside `[AllowGC]`; recognized managed pools are allowed | KS001-KS005 |
| Zero-GC (opt-in) | `[assembly: NoGC]` | No GC allocations at all outside `[AllowGC]`; memory comes from native backings | KS001-KS006 |

- An assembly with neither attribute is not checked. `--all` checks it anyway, at the `PooledGC` level, to see how far
  hand-written C# is from qualifying.
- An assembly with both attributes fails with KS000, and nothing else is checked.
- The verifier is static: it can't see "steady state". At the `PooledGC` level that means renting and returning
  through a recognized pool is allowed, and every other allocation (including creating a pool that is a class) needs
  `[AllowGC]`, typically on one-time setup. The runtime half of the promise is a test: `AllocAssert.Zero` from
  KeenSharp.Testing asserts that `GC.GetAllocatedBytesForCurrentThread()` stays flat after warm-up.

## Rules

| Rule | Severity | Level | Rejects |
| --- | --- | --- | --- |
| KS000 | Error | both | An invalid level: both attributes, or a level that disagrees with the build's `KeenSharpVerifyLevel` |
| [KS001](KS001.md) | Error | both | `new` of a reference type: classes, delegates, closures, iterator state machines |
| [KS002](KS002.md) | Error | both | Boxing a value type |
| [KS003](KS003.md) | Error | both | Allocating a managed array |
| [KS004](KS004.md) | Error | both | Calling a member known to allocate (including pool members that allocate per call) |
| [KS005](KS005.md) | Warning | both | A `System.String` literal outside a throw path |
| [KS006](KS006.md) | Error | `NoGC` | Calling into a recognized managed pool |

## Running it

In a project, set `<KeenSharpVerifyLevel>PooledGC</KeenSharpVerifyLevel>` (or `NoGC`) and declare the same level in
code; the verifier runs after compilation through `KeenSharp.Build.targets`. The property only turns the tooling on
(the annotations, Patina strict mode, the verifier) and says which level to expect; the attribute is what the
verifier reads, so the assembly carries its promise. If they disagree, the build fails with KS000. Set
`<KeenSharpVerify>false</KeenSharpVerify>` to skip the verifier.

From the command line:

```shell
keensharp-verify bin/Release/net10.0/MyLib.dll --ref <reference dir or file> [--level PooledGC|NoGC] [--all]
```

The summary line names the level each assembly was checked at:

```text
keensharp-verify: MyLib.dll [PooledGC]: 120 methods checked, 0 error(s), 0 warning(s), 2 [AllowGC] site(s).
```
