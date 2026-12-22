# What to look for in the bug pass

Each row is a way Aurora code has broken, or can. The linked note, under
`Internal/DOCUMENTATION/ClaudeMemory/Mistakes/` or `Decisions/`, says why; open it when a row matches, not before.
A row is a place to look. A finding still needs an input that gives a wrong result.

A mistake that gets its own `Mistakes/` note and could be seen in a diff gets a row here in the same change.

## Engine
| Look for | What goes wrong | Note |
|---|---|---|
| a `ref` or span into a pool column used after a call that can add a row to that pool; any child measure or arrange can | the pool grew, the write lands in the old array | `ref-across-pool-growth` |
| controls destroyed or rebuilt during a press, release, tap or drag end, also through an event the handler raises | layout state goes stale and a later screen breaks; it belongs in `Engine.Post` | `rebuild-inside-pointer-dispatch` |
| `Render` code reading a control's rect, size, margins or `hidden` | those are pool rows, the access check throws; copy to a plain field on Main | `render-thread-reads-pool-row` |
| a plain field eased in `OnTick` with no `WorkScheduler.RequestFrameAt` | the app sleeps mid-ease and the motion jumps | `ontick-easing-sleeps-under-idle-wait` |
| a call that invalidates layout from inside `Measure` or `Arrange` | the control stays dirty, or its subtree is skipped | `arrange-must-exit-clean` |
| a child arranged by hand but measured at `availableSize` | an empty panel takes the whole offer | `measure-child-panel-at-arrange-size` |
| a horizontal stack with a child that has no preferred height | it measures unbounded tall | `star-child-in-unbounded-stack` |
| a loop that adds a stride to a float and derives an index back from it | rounding returns the same index, the loop never ends | `page-index-from-float-y-loops` |
| a new type or XSD name already used in another namespace | boot throws, or XML resolves to the wrong type | `parallel-stack-name-collisions` |
| a child added under a parent that may be destroyed; posted work or a stored lambda that touches a control later | the child outlives its parent; the work runs on a dead control | `destroyed-parent-orphans` |
| a changed default on an XML property | defaults are not written, so every saved file changes meaning | `xml-save-skips-defaults` |
| a queue submit or present outside the queue's lock | on some GPUs two threads share one queue | `device-queue-slots` |
| a Vulkan object destroyed while a frame in flight can still use it | validation error or device loss | `aurora-code` 27 |
| a prompt, or anything that can refuse, in a `Commit` shutdown step | nothing there can suspend | CLAUDE.md, Shutdown |

## Any C#
- **Deleted lines.** For each guard, unsubscribe, `Dispose`, `Destroy`, dirty mark, flush or null check that went:
  what did it protect, and what does that now?
- **Callers.** A changed signature, return value or meaning: read every caller. A renamed action or XML attribute:
  grep the `*.axml` of every host.
- **Edges.** Empty, one item, the last item, a full buffer, index 0, a negative size.
- **Half done.** An exception or early return between two changes that belong together; a file written in place.
- **Late results.** Background work landing after its target was closed, replaced or edited.
- **Lifetime.** An event subscribed on something that lives longer, with no unsubscribe.
- **Streams and text.** `Stream.Read` with its return value ignored; numbers parsed or written to a file without
  `CultureInfo.InvariantCulture` (this machine may use a decimal comma).
- **Slips.** Swapped arguments of one type, x for y, `<` for `<=`, integer division, a copied block with one name not
  changed.
