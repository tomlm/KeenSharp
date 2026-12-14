# CellBuffer.Baseline

A trimmed copy of the XTerm.NET terminal buffer (`src/XTerm.NET/Buffer`, MIT,
Copyright (c) 2025 Tom Laird-McConnell), used as the "before" side of the Keen# milestone 1 spike.
Its allocation behavior is unchanged: `CircularList<BufferLine>` of class lines, each with its own
`BufferCell[]`, recycling only the line a full ring evicts.

**Kept**

- `AttributeData`: the three packed ints with the boolean flags and colors. Underline color interning was dropped.
- `BufferCell`: code point, width and attributes. Grapheme clusters were dropped, so cells hold code points only.
- `CircularList<T>`: unchanged, including `Splice(params T[])`.
- `BufferLine`: the cell core (indexer, `SetCell`, `SetSingleWidthRun`, `Fill`, `ReplaceCells`, `Resize`,
  `ResetInPlace`, `CopyCellsFrom`, `GetTrimmedLength`, `TranslateToString`, version counter).
- `TerminalBuffer`: cursor, scroll region, `ScrollUp` (with line recycling), `ScrollDown`, the scrollback
  ring, and `Resize`.

**Cut**

- Images, sixel, hyperlinks, marks, sized text runs, the per-line render cache and `LineAttribute`.
- Left/right margins (`ScrollMarginColumns`).
- Reflow on resize. Lines are truncated or padded instead.
- The `LineExitedViewport` and `Trimmed` events. `TrimmedLines` still counts.
- The saved cursor.

**Added**

The same small write API as `CellBuffer.NoGC` (`Print`, `LineFeed`, `EraseInLine`, `EraseInDisplay`), so
both can be driven by one test and benchmark harness. These follow what XTerm.NET's input handler does for
these operations.
