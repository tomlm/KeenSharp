# KeenSharp verifier rules

`keensharp-verify` checks every method body of an assembly marked `[assembly: NoGC]` and fails the build on GC
allocations. Members and types marked `[AllowGC]` are skipped, along with the compiler-generated code for them
(lambdas, local functions, iterator and async state machines), and every `[AllowGC]` site is listed in the
verifier's summary.

| Rule | Severity | Rejects |
| --- | --- | --- |
| [KS001](KS001.md) | Error | `new` of a reference type: classes, delegates, closures, iterator state machines |
| [KS002](KS002.md) | Error | Boxing a value type |
| [KS003](KS003.md) | Error | Allocating a managed array |
| [KS004](KS004.md) | Error | Calling a BCL member known to allocate |
| [KS005](KS005.md) | Warning | A `System.String` literal outside a throw path |

In a project, the verifier runs after compilation through `KeenSharp.Build.targets`; set
`<KeenSharpVerify>false</KeenSharpVerify>` to skip it. From the command line:

```shell
keensharp-verify bin/Release/net10.0/MyLib.dll --ref <reference dir or file> [--all]
```

`--all` checks an assembly without the marker, to see how far hand-written C# is from qualifying.
