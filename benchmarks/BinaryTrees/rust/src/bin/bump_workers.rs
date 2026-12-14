// binary-trees with the same parallel structure as the Keen# lowerings: N long-lived worker threads, each owning one
// bumpalo arena that it resets after every tree; worker w takes trees w, w+N, w+2N, ... of every depth. The
// like-for-like Rust counterpart of BinaryTrees.NoGC/PooledGC at --workers N (Rust #5 instead makes a fresh arena per
// tree under rayon). N comes from RAYON_NUM_THREADS (default 4), which run-hyperfine.ps1 sets. Not a Benchmarks Game
// entry. Output matches the other variants byte for byte.

use bumpalo::Bump;
use std::thread;

struct Tree<'a> {
    left: Option<&'a Tree<'a>>,
    right: Option<&'a Tree<'a>>,
}

fn item_check(tree: &Tree) -> i32 {
    if let (Some(left), Some(right)) = (tree.left, tree.right) {
        1 + item_check(right) + item_check(left)
    } else {
        1
    }
}

fn bottom_up_tree<'r>(arena: &'r Bump, depth: i32) -> &'r Tree<'r> {
    let tree = arena.alloc(Tree { left: None, right: None });
    if depth > 0 {
        tree.right = Some(bottom_up_tree(arena, depth - 1));
        tree.left = Some(bottom_up_tree(arena, depth - 1));
    }
    tree
}

fn main() {
    let n = std::env::args().nth(1).and_then(|n| n.parse().ok()).unwrap_or(10);
    let workers: i32 = std::env::var("RAYON_NUM_THREADS").ok().and_then(|w| w.parse().ok()).filter(|&w| w > 0).unwrap_or(4);
    let min_depth = 4;
    let max_depth = if min_depth + 2 > n { min_depth + 2 } else { n };

    {
        let arena = Bump::new();
        let depth = max_depth + 1;
        let tree = bottom_up_tree(&arena, depth);
        println!("stretch tree of depth {}\t check: {}", depth, item_check(tree));
    }

    let long_lived_arena = Bump::new();
    let long_lived_tree = bottom_up_tree(&long_lived_arena, max_depth);

    let handles: Vec<_> = (0..workers)
        .map(|worker| {
            thread::spawn(move || {
                let mut arena = Bump::new();
                let mut checks = Vec::new();
                let mut depth = min_depth;
                while depth <= max_depth {
                    let iterations = 1 << ((max_depth - depth + min_depth) as u32);
                    let mut chk = 0;
                    let mut i = worker;
                    while i < iterations {
                        arena.reset();
                        chk += item_check(bottom_up_tree(&arena, depth));
                        i += workers;
                    }
                    checks.push(chk);
                    depth += 2;
                }
                checks
            })
        })
        .collect();

    let per_worker: Vec<Vec<i32>> = handles.into_iter().map(|h| h.join().unwrap()).collect();
    let mut depth = min_depth;
    let mut d = 0;
    while depth <= max_depth {
        let iterations = 1 << ((max_depth - depth + min_depth) as u32);
        let chk: i32 = per_worker.iter().map(|c| c[d]).sum();
        println!("{}\t trees of depth {}\t check: {}", iterations, depth, chk);
        depth += 2;
        d += 1;
    }

    println!("long lived tree of depth {}\t check: {}", max_depth, item_check(long_lived_tree));
}
