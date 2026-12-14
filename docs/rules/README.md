# KeenSharp allocation analyzer rules

`KeenSharp.Analyzers.Allocations` is optional tooling, not part of the language: Keen# allows GC allocations anywhere,
as C# does. The analyzer (`keensharp-allocations`) reads a built assembly with Mono.Cecil and warns about GC-heap
allocations in the code you mark:

- `[AllocationFree]` on a method, constructor, property, event, class or struct, or `[assembly: AllocationFree]` for
  every type. The nearest marker wins.
- `[AllocationFree(false)]` leaves a member or type out, for example one-time setup or output under an
  assembly-level marker.
- Compiler-generated code for a marked member (lambdas, local functions, iterator and async state machines) is checked
  with it.

Allocating through an allocator or pool is fine, managed or native: KeenSharp's `Arena`, `Pool<T>`, `InstancePool<T>`,
`OwnedArray<T>` and `NativeArena`, `ArrayPool<T>`, and the others in
[recognized-pools.txt](../../src/KeenSharp.Analyzers.Allocations/recognized-pools.txt). So is `throw new X(...)`: an
exception allocates only on a failure path.

The analyzer is static, so it can't see "steady state". The runtime check is a test: `AllocAssert.Zero` from
KeenSharp.Testing asserts that `GC.GetAllocatedBytesForCurrentThread()` stays flat after warm-up.

## Rules

| Rule | Severity | Reports |
| --- | --- | --- |
| KS000 | Error | The assembly can't be read |
| [KS001](KS001.md) | Warning | `new` of a reference type: classes, delegates, closures, iterator state machines |
| [KS002](KS002.md) | Warning | Boxing a value type |
| [KS003](KS003.md) | Warning | Allocating a managed array |
| [KS004](KS004.md) | Warning | Calling a member known to allocate (including pool members that allocate per call) |
| [KS005](KS005.md) | Warning | A `System.String` literal outside a throw path |

KS006 (a managed pool in a `NoGC` assembly) was removed with the verification levels on Dec 14, 2026.

## Running it

In a project, set `<KeenSharpCheckAllocations>true</KeenSharpCheckAllocations>`: the analyzer runs after compilation
through `KeenSharp.Build.targets`, and its findings are build warnings at source locations. It is off by default.

From the command line:

```shell
keensharp-allocations bin/Release/net10.0/MyLib.dll --ref <reference dir or file> [--refs-file <list>] [--all] [--quiet]
```

`--all` checks every method, marked or not, to see how far code is from allocation-free. The summary line:

```text
keensharp-allocations: MyLib.dll: 120 [AllocationFree] methods checked, 0 warning(s), 4 allocator or pool call(s).
```
