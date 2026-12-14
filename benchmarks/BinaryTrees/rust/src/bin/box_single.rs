// binary-trees, single-threaded, one Box per node: the like-for-like Rust counterpart of a program that allocates
// and frees every node individually (the C# GC variant at --workers 1, or Keen# without an arena). Not a Benchmarks
// Game entry; written for the comparison in ../../README.md. Output matches the other variants byte for byte.

struct Tree {
    left: Option<Box<Tree>>,
    right: Option<Box<Tree>>,
}

fn item_check(tree: &Tree) -> i32 {
    match (&tree.left, &tree.right) {
        (Some(left), Some(right)) => 1 + item_check(right) + item_check(left),
        _ => 1,
    }
}

fn bottom_up_tree(depth: i32) -> Box<Tree> {
    if depth > 0 {
        Box::new(Tree {
            left: Some(bottom_up_tree(depth - 1)),
            right: Some(bottom_up_tree(depth - 1)),
        })
    } else {
        Box::new(Tree { left: None, right: None })
    }
}

fn main() {
    let n = std::env::args().nth(1).and_then(|n| n.parse().ok()).unwrap_or(10);
    let min_depth = 4;
    let max_depth = if min_depth + 2 > n { min_depth + 2 } else { n };

    {
        let depth = max_depth + 1;
        let tree = bottom_up_tree(depth);
        println!("stretch tree of depth {}\t check: {}", depth, item_check(&tree));
    }

    let long_lived_tree = bottom_up_tree(max_depth);

    let mut depth = min_depth;
    while depth <= max_depth {
        let iterations = 1 << ((max_depth - depth + min_depth) as u32);
        let mut chk = 0;
        for _ in 0..iterations {
            let tree = bottom_up_tree(depth); // freed node by node at the end of each iteration
            chk += item_check(&tree);
        }
        println!("{}\t trees of depth {}\t check: {}", iterations, depth, chk);
        depth += 2;
    }

    println!("long lived tree of depth {}\t check: {}", max_depth, item_check(&long_lived_tree));
}
