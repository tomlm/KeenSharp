# binary-trees in Rust (Benchmarks Game Rust #5)

[`src/main.rs`](src/main.rs) is the Benchmarks Game's
[binary-trees Rust #5](https://benchmarksgame-team.pages.debian.net/benchmarksgame/program/binarytrees-rust-5.html),
copied unchanged (3-Clause BSD License). In December 2026 it was the fastest Rust entry and second overall, at
1.07 s on the game's machine. It allocates every node individually from a [bumpalo](https://crates.io/crates/bumpalo)
`Bump` arena, one arena per tree. [rayon](https://crates.io/crates/rayon) runs the depths, and the trees within each
depth, in parallel.

## Building

Requires a Rust toolchain ([rustup](https://rustup.rs)).

```shell
cargo build --release
target/release/binarytrees 21
```

- The game builds with `rustc -C opt-level=3 -C target-cpu=ivybridge -C codegen-units=1`. [Cargo.toml](Cargo.toml)
  sets the same `opt-level` and `codegen-units`. [.cargo/config.toml](.cargo/config.toml) sets
  `target-cpu=native`, the counterpart of the C# builds' `IlcInstructionSet=native`.
- The game doesn't publish its crate versions. Cargo.toml pins exact versions (`bumpalo 3.20.4`, `rayon 1.12.0`),
  and [Cargo.lock](Cargo.lock) pins everything else. It was built and checked with rustc 1.100.1
  (x86_64-pc-windows-msvc).
- `RAYON_NUM_THREADS` sets the thread count. `../run-binarytrees.ps1` sets it to its `-Workers` value (default 4), the
  same count the C# variants use.
