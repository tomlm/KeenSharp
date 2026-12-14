// binary-trees, single-threaded, one bumpalo arena reused with reset() for every tree: the like-for-like Rust
// counterpart of the Keen# lowerings run with --workers 1 (one arena per worker, Reset() after each tree). Not a
// Benchmarks Game entry; written for the comparison in ../../README.md. Output matches the other variants byte for byte.

use bumpalo::Bump;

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

    let mut arena = Bump::new();
    let mut depth = min_depth;
    while depth <= max_depth {
        let iterations = 1 << ((max_depth - depth + min_depth) as u32);
        let mut chk = 0;
        for _ in 0..iterations {
            arena.reset(); // frees every node at once and keeps the largest chunk
            let tree = bottom_up_tree(&arena, depth);
            chk += item_check(tree);
        }
        println!("{}\t trees of depth {}\t check: {}", iterations, depth, chk);
        depth += 2;
    }

    println!("long lived tree of depth {}\t check: {}", max_depth, item_check(long_lived_tree));
}
