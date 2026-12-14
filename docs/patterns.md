# Classic Rust ownership patterns: Rust vs C# + Patina vs Keen#

This is a conformance list for Keen#: the patterns every Rust programmer knows, written three ways. Each one is a test case. If Keen# can't express a pattern cleanly, or the C# + Patina version shows a hazard Keen# doesn't remove, that's a design gap.

The Patina column describes expected behavior from Patina's design (`[Owned]`, `[Owns]`, `[Borrowed]`, `[Consuming]`, `[return: This]`, strict mode). Verify each entry against the analyzer and turn the examples into tests.

Legend: ✅ handled · ⚠️ partial or with friction · ❌ not handled · ❓ undecided

## Summary

| # | Pattern | What it tests | C# + Patina | Keen# |
| --- | --- | --- | --- | --- |
| 1 | RAII / `Drop` | Deterministic cleanup | ⚠️ warns on missing `using` | ✅ automatic drop |
| 2 | Use after move | Moves are tracked | ✅ diagnostic | ✅ error |
| 3 | Aliasing XOR mutability | No mutation while borrowed | ⚠️ | ✅ (decided in design.md) |
| 4 | Iterator invalidation | Classic borrow-checker win | ⚠️ runtime exception only | ✅ same rule as #3 |
| 5 | `Option::take` / `mem::replace` | Moving out of a field | ⚠️ manual | ✅ `take` |
| 6 | Consuming builder | Moves through method calls | ✅ `[Consuming]`, `[return: This]` | ✅ `[Consuming]`; `[return: This]` inferred |
| 7 | Typestate | Consuming state transitions | ✅ `[Consuming]` | ✅ `[Consuming]` |
| 8 | Zero-cost iterator chains | No allocation in closures | ❌ closures allocate | ✅ struct closures |
| 9 | Zero-copy parser | Borrows held by a struct | ⚠️ `ref struct` only | ⚠️ `ref struct` only |
| 10 | `Rc` / `Weak` trees | Shared ownership, cycles | ✅ GC | ✅ GC classes (decided) |
| 11 | `RefCell` / `Cell` | Interior mutability | ✅ GC | ⚠️ via GC classes (decided) |
| 12 | Arena + indices | Graphs without shared ownership | ✅ with pools | ✅ arenas: objects shared freely inside one |
| 13 | Disjoint borrows | Two mutable borrows at once | ❌ | ✅ fields; ⚠️ spans via `SplitAt` |
| 14 | Non-lexical lifetimes | Borrows end at last use | ❓ | ✅ (decided) |
| 15 | `Send` / `Sync` | Data-race freedom | ❌ | ❌ non-goal for v1 |
| 16 | Doubly linked list | The classic stress test | ✅ GC | ✅ GC classes or arena |
| 17 | `Cow` | Borrow or own | ❌ | ⚠️ as a `ref struct` |
| 18 | `Result` + `?` | Errors without allocation | ⚠️ | ✅ `Result<T, E>` |

What the compiler buys over the analyzer is clearest in #1, #5, #6, #7, #8 and #13: those are code Keen# writes or rules it can express that Patina can only warn about.

## 1. RAII / `Drop`

**Rust**

```rust
{
    let guard = mutex.lock().unwrap();
    // use guard
} // unlocked here, always
```

**C# + Patina**

```csharp
// correct only if you remember `using`; Patina warns if you forget.
using var file = File.OpenRead(path);
```

**Keen#**

```csharp
// drop is automatic for owned values; no `using` needed.
var file = File.OpenRead(path);   // owned (FileStream is IDisposable): Dispose runs at scope end
```

## 2. Use after move

**Rust**

```rust
let a = vec![1, 2, 3];
let b = a;
println!("{:?}", a); // error: borrow of moved value
```

**C# + Patina**

```csharp
// compiles; Patina reports use after move.
var a = pool.Rent();
Send(a);
a.Clear(); // PATINA: 'a' was moved
```

**Keen#**

```csharp
// the move is explicit and later use is an error.
var a = new Buffer();
Send(move a);
a.Clear(); // error: 'a' was moved on the line above
```

## 3. Aliasing XOR mutability

**Rust**

```rust
let mut v = vec![1, 2, 3];
let first = &v[0];
v.push(4);          // error: cannot borrow `v` as mutable because it is also borrowed
println!("{first}");
```

**C# + Patina**

```csharp
// compiles. List<T> may reallocate, and a span into it would dangle.
var first = CollectionsMarshal.AsSpan(list)[0..1];
list.Add(4);                  // silently invalidates `first`
```

**Keen#**

```csharp
// while a shared borrow of `v` is alive, mutating `v` is an error.
var first = v.AsSpan()[0..1];
v.Add(4);                     // error: 'v' is borrowed by 'first' (used on the next line)
Use(first);
```

## 4. Iterator invalidation

**Rust**

```rust
for x in &v {
    if *x > 2 { v.push(0); } // error: cannot borrow `v` as mutable
}
```

**C# + Patina**

```csharp
// compiles; throws InvalidOperationException at runtime.
foreach (var x in list)
    if (x > 2) list.Add(0);
```

**Keen#**

```csharp
// the foreach holds a shared borrow; mutation inside it is a compile error.
foreach (var x in v)
    if (x > 2) v.Add(0);      // error: 'v' is borrowed by this foreach
```

## 5. `Option::take` / `mem::replace`

**Rust**

```rust
let old = self.buffer.take();                      // leaves None
let prev = std::mem::replace(&mut self.state, State::Idle);
```

**C# + Patina**

```csharp
// manual, and easy to forget the second line.
var old = _buffer;
_buffer = null;
```

**Keen#**

```csharp
// `take` moves out of the field and leaves it empty, in one step.
var old = take this.buffer;
```

## 6. Consuming builder

**Rust**

```rust
let req = Request::builder().url(u).header(h).build(); // each call takes `self`
```

**C# + Patina**

```csharp
// [Consuming] marks the terminal step; [return: This] lets the chain pass ownership through.
public class RequestBuilder : IDisposable
{
    [return: This] public RequestBuilder Url(string url) { _url = url; return this; }
    [return: This] public RequestBuilder Header(string h) { _headers.Add(h); return this; }
    [Consuming] public Request Build() { var r = new Request(_url, _headers); Dispose(); return r; }
}

var req = new RequestBuilder().Url(u).Header(h).Build();   // clean: the temporary flows into Build
var b = new RequestBuilder().Url(u);
var req2 = b.Build();
b.Header(h);                  // Patina: 'b' was consumed by 'Build()'
```

**Keen#**

```csharp
// only the terminal step is marked; methods that return this pass ownership through (inferred).
public class RequestBuilder
{
    public RequestBuilder Url(string url) { _url = url; return this; }
    public RequestBuilder Header(string h) { _headers.Add(h); return this; }
    [Consuming] public Request Build() => new Request(_url, take _body, _headers);
}

var req = new RequestBuilder().Url(u).Header(h).Build();
b.Build();
b.Header(h);                  // error: 'b' was consumed by 'Build()'
```

Marking `Url` and `Header` `[Consuming]` too would be a trap: `b.Url(u);` as a statement would move `b` and drop the discarded result.

## 7. Typestate

**Rust**

```rust
let conn = Conn::<Closed>::new();
let conn = conn.open()?;       // Conn<Closed> consumed, Conn<Open> returned
conn.send(data);
```

**C# + Patina**

```csharp
// [Consuming] on the transition makes the old state unusable.
public class ClosedConn : IDisposable
{
    [Consuming] public OpenConn Open() { ... }
}

var closed = new ClosedConn();
var open = closed.Open();
closed.Open();                // Patina: 'closed' was consumed by 'Open()'
```

**Keen#**

```csharp
// the same attribute; the compiler drops the receiver for the method.
public class ClosedConn
{
    [Consuming] public OpenConn Open() { ... }
}

var conn = new ClosedConn();
var open = conn.Open();
conn.Open();                  // error: 'conn' was consumed by 'Open()'
```

## 8. Zero-cost iterator chains

**Rust**

```rust
let n = data.iter().filter(|&&b| b >= threshold).count(); // inlined, no allocation
```

**C# + Patina**

```csharp
// the lambda captures `threshold`, allocating a closure and a delegate.
var n = data.Count(b => b >= threshold);
// The allocation-free version is a hand-written loop.
```

**Keen#**

```csharp
// the same code; the lambda lowers to a struct closure.
var n = data.Count(b => b >= threshold);
```

## 9. Zero-copy parser holding borrows

**Rust**

```rust
struct Parser<'a> { input: &'a str, pos: usize }
```

**C# + Patina**

```csharp
// possible only as a ref struct (like Utf8JsonReader).
ref struct Parser { ReadOnlySpan<byte> _input; int _pos; }
```

**Keen#**

```csharp
// the same. Borrows can live in a ref struct but never in an owned type
// (the no-lifetimes rule). The parser can't be stored in a field or returned;
// it must produce owned results.
ref struct Parser { ReadOnlySpan<byte> input; int pos; }
```

This is the main cost of having no lifetime annotations. It matches the established .NET pattern, so C# developers already know it.

## 10. Shared ownership: `Rc` / `Weak` trees

**Rust**

```rust
struct Node { parent: Weak<RefCell<Node>>, children: Vec<Rc<RefCell<Node>>> }
```

**C# + Patina**

```csharp
// ordinary GC classes; parent links and cycles just work.
class Node { public Node? Parent; public List<Node> Children = new(); }
```

**Keen#**

```csharp
// shared, cyclic structures use ordinary (non-owned) GC classes.
shared class Node { public Node? Parent; public List<Node> Children = new(); }
```

`shared class` (exact syntax open) opts a type out of single ownership: it behaves like normal C#, and the GC handles cycles. No `Rc`, `Weak` or reference counting is needed.

## 11. Interior mutability: `RefCell` / `Cell`

**Rust**

```rust
let counter = Rc::new(RefCell::new(0));
*counter.borrow_mut() += 1;
```

**C# + Patina**

```csharp
// shared mutable state is normal C#.
class Counter { public int Value; }
```

**Keen#**

```csharp
// shared mutable state lives in shared classes, as in C#.
// Owned types are mutated through exclusive (`ref`) borrows; there is no RefCell.
shared class Counter { public int Value; }
```

## 12. Arena + indices

**Rust**

```rust
struct Graph { nodes: Vec<Node>, edges: Vec<(NodeId, NodeId)> }
```

**C# + Patina**

```csharp
// arrays of structs from a pool, with integer handles.
```

**Keen#**

```csharp
// an arena owns the nodes; inside it they refer to each other directly, with no handles or indices.
var arena = new Arena();
var graph = new(arena) Graph();
var a = new(arena) Node();
var b = new(arena) Node();
graph.Connect(a, b);                  // fine: shared freely inside the arena
// the arena drops at the end of the scope (or at arena.Reset()) and frees every node at once;
// no node can outlive it (Patina's PAT032, PAT035), and a node keeps no drop of its own
```

## 13. Disjoint borrows

**Rust**

```rust
let (left, right) = buf.split_at_mut(mid);
swap_halves(left, right);

let a = &mut self.x;
let b = &mut self.y;  // fine: different fields
```

**C# + Patina**

```csharp
// nothing stops overlapping mutable spans.
var left = span[..mid];
var right = span[(mid - 1)..];  // overlaps; compiles
```

**Keen#**

```csharp
// distinct fields can be borrowed exclusively at the same time.
Fill(ref this.x, ref this.y);   // OK: disjoint fields
Fill(ref this.x, ref this.x);   // error: 'this.x' borrowed exclusively twice

// Spans: SplitAt returns two non-overlapping exclusive borrows.
var (left, right) = buf.SplitAt(mid);
```

Overlapping slices made by hand from one span are not checked; spans stay memory-safe, so the risk is logic errors, not corruption.

## 14. Non-lexical lifetimes

**Rust**

```rust
let mut v = vec![1];
v.push(v.len());     // accepted since Rust 2018: the shared borrow ends before push
```

**Keen#**

```csharp
// borrows end at their last use, not at the end of the scope.
var first = v[0];          // shared borrow, last used here
v.Add(first);              // OK
```

Drops still happen at scope end. Only borrows use last-use lifetimes.

## 15. `Send` / `Sync`

**Rust**

```rust
let data = vec![1, 2, 3];
std::thread::spawn(move || println!("{data:?}")); // data must be Send
```

**Keen#**

```csharp
// ownership can be moved into a task, but data-race freedom is not checked in v1.
var data = new Buffer();
Task.Run(() => Process(move data));
```

Thread-safety checking is a non-goal for v1.

## 16. Doubly linked list

The famous "Learning Rust With Entirely Too Many Linked Lists" stress test.

**Keen#**

```csharp
// Keen#, option A: shared classes, exactly like C#.
shared class ListNode<T> { public T Value; public ListNode<T>? Prev, Next; }

// Keen#, option B: nodes from one arena, linked directly (arena objects are shared freely inside it);
// freed all at once when the arena drops or resets.
class ArenaNode<T>
{
    public T Value;
    public ArenaNode<T>? Prev, Next;
    public ArenaNode(T value, ArenaNode<T>? prev) { Value = value; Prev = prev; }
}

var arena = new Arena();
var first = new(arena) ArenaNode<int>(1, prev: null);
var second = new(arena) ArenaNode<int>(2, prev: first);
first.Next = second;                                // links both ways are fine inside one arena
```

## 17. `Cow` (borrow or own)

**Rust**

```rust
fn normalize(s: &str) -> Cow<str> {
    if s.contains(' ') { Cow::Owned(s.replace(' ', "_")) } else { Cow::Borrowed(s) }
}
```

**Keen#**

```csharp
// a ref struct holding either a borrowed span or an owned Utf8String.
ref struct CowUtf8 { ReadOnlySpan<byte> borrowed; Utf8String? owned; }
```

## 18. `Result` + `?`

**Rust**

```rust
let cfg = read_config(path)?;
```

**Keen#**

```csharp
// Result<T, E> for expected failures; exceptions are reserved for panics.
var cfg = ReadConfig(path).Try();   // propagation syntax is an open question
```
