---
name: aurora-codereview
description: Review C# changes in Aurora for bugs and against the aurora-code rules — a diff, a commit, a range or named files, in the Arktis root and Thorium. Use only when the user asks to review, check or audit C#; never on your own after writing code. Reports findings; never fixes.
---

# Reviewing C# in Aurora

Two passes: **bugs**, then the **rules**. The rules are `aurora-code`'s. Load it first. This skill says only how to
check a change against them and cites them by number; it never restates or reinterprets one. A rule that seems wrong for
the case is a question to the user, not a finding and not an exemption.

Rule numbers are `aurora-code`'s. When `aurora-code` renumbers, this file, `scan.sh` and `_Build/ReviewScan.cs`
renumber in the same change.

## What is reviewed
- Default: the working tree and untracked `.cs` against `HEAD`, in the Arktis root and in `Thorium/`. Otherwise a
  commit, an `a..b` range, or named files (their changed lines).
- Rules look at added and changed lines only. A changed line puts its whole statement under review; a rewritten method
  puts the method. A line that only moved or re-indented is not a rewrite — compare it with the `-` side.
- Bugs look at deleted lines too, and at untouched code the change now breaks.
- Other untouched code is not reported, even beside a finding: existing code changes only when a change rewrites
  that statement anyway. New lines follow every rule even where the file around them doesn't.
- C# only. GLSL is `shader-pipeline`'s; XML data files are CLAUDE.md's, except where the C# change breaks one.
- The review reports and stops. A fix is a change and goes through CLAUDE.md §2.

## 1. Scan
```bash
bash .claude/skills/aurora-codereview/scan.sh [<commit> | <a>..<b>] [<file.cs>...]
```
`--whole <file.cs>...` takes every line of the files. It prints `file:line  rule N  what | code`, SDK analyzer and
compiler warnings as `file:line  CA2022  …`, and a last line with how much it read and whether types were on.

- **Read the last line first.** `0 changed lines` means nothing was reviewed, not that nothing is wrong. Exit code 2
  means it could not scan.
- Patterns: 8, 9, 11, 35 (`params object[]`), 37, 43, 48, 49, 52. With types: 1 (captures, new delegates, `foreach`
  over an interface), 7, 29, 31 (hidden copies), 34, 35 (boxing), 51. `types off` says why; 7, 29 and 51 are then
  patterns with false hits, and the rest of the typed ones are yours to read for.
- A hit is a lead, not a finding: open the line, confirm it, drop the others without mentioning them. A rule 1 hit
  names its method, which is often enough to settle frame reach.
- A compiler warning is worth a look, not a finding by itself: say what goes wrong, or drop it.

## 2. Bugs
`bugs.md` beside this file is the checklist.

- **Who looks.** `aurora-reviewer` when the change is over about 100 lines, or touches pools, threads, pointer dispatch
  or Vulkan. Below that, read it yourself. The agent has none of the session, which is the point: you may have written
  this code.
- **Its brief:** the exact diff command, one line on what the change is for, and nothing about where you think it is weak.
- **Its report is not evidence** (CLAUDE.md §8). Open the code for each candidate and follow its `when`. Report what you
  confirmed. One you could neither confirm nor rule out is reported as unconfirmed, with what is missing.
- It also lists plain matches with the Engine table of `bugs.md`, symptom or not. Open the row's note and decide: report
  it when the note's cause is there, drop it when something stops it.
- Run it beside step 3, not before it.

## 3. Rules
Read hunks, not files: `git diff -U3 HEAD -- <file>`. Widen to the enclosing method only where a rule needs
it — frame reach, a loop's bound, where a span was fetched.

**Frame reach first.** For each changed method, decide whether the frame loop reaches it: an action named by
a `<Step>` in `Frame.frame.axml` and what it calls, `Measure` / `Arrange`, `HandleUI`, input handlers,
`OnTick`, `UpdateFrameData`, `Renderer.Draw`. Bootstrap and Shutdown actions, importers, tests and tooling
are not frame code — rule 1 is off there, every other rule is on. Undecided after one grep of the callers →
report rule 1 findings as plausible.

| Rules | Look for |
|---|---|
| 1 (frame code) | `new` of a class or array, `$"…"` / concatenation / `ToString`, a struct cast to an interface, `yield`; the scan has captures, delegates and interface `foreach` |
| 2, 4, 5 | a list grown then `ToArray` where the count was computable; `stackalloc` over 1 KB or inside a loop; `Rent` without `Return` in `finally`; a method returning a new collection |
| 3, 17 | a per-frame buffer that is `static`, or a local `new` each call; a list other steps read that isn't a handle-less pool |
| 6 | a field write, `+=` or any read through a mapped pointer |
| 7–11 | `List<T>` where the count was knowable (child collections of an `[A_XSDType]` are exempt); nesting; `[,]`; linear search over 16+ items; a struct key without `IEquatable<T>` / `GetHashCode` |
| 12–28 | per-row data in fields; a column struct with managed fields; a span stored or used after an `Append`; a `GetRef` / span write with no `MarkContentDirty` / `MarkRangeDirty`; a dense index kept across frames; a stale handle used without `Alive` / `DenseOf`; rows shifted by hand; pool access missing from the step's `Reads=` / `Writes=` (grep `Frame.frame.axml`); events or a shared dirty flag instead of a `PoolCursor`; threading nobody asked for |
| 30–37 | a class for a value; mutating struct members not split; a class or array carrying results; a struct parameter without `in` / `ref`; a virtual or interface call in a data loop; floats for integer data |
| 38–42 | a loop bound on a field or `Count` instead of the local array or span; invariants inside the loop; the O(n) test before the O(1); a data-bounded loop without a cap, or a cap without `Log.Once()` in frame code |
| 43–47 | a predicate not phrased as a question; a query named like an action; short names in control flow, long ones in a formula; two metaphors in one algorithm; a collection name that doesn't say its index. Clear misses only, not taste |
| 50, 53, 54 | braces on a single-statement body; a one-expression member not `=>`; a callee above its caller |
| 56–61 | a comment saying why — tradeoff, rejected option, budget, consequence; one comment per field; a method comment longer than one short line; comments in a plain ~20-line method; an edited comment that grew; a short widow line |
| Scope of a change | a feature, abstraction, option or error path nobody asked for. Only when you know what was asked |

A rule 1 finding says `measured` with its bytes, from a capture or `aurora-optimize`'s bench, or `unmeasured`: .NET 10
keeps some small objects off the heap, so a `new` is not proof of an allocation.

## 4. Report
Through the `ReportFindings` tool when it is there: `category` is `bug` or `rule-N`, `summary` what is wrong and the
fix, `failure_scenario` the input and the wrong result (for a rule, what it costs). Without the tool:
```
file:line · bug or rule N · what is wrong · the fix
```
- One problem per finding. The same rule several times in one method is one finding with a line range.
- Order: bugs; then frame allocation (1, 3), mapped memory (6) and pool correctness (19–24); then types and
  collections; then LINQ; then naming, formatting and comments.
- A finding that rests on something unconfirmed (frame reach, a caller not read) says so.
- Nothing found: `No bugs found, nothing against aurora-code.`
- Last, `Not checked:` with what the review couldn't settle, `types off` included — only when there is something.
- No summary of the change, no praise, no other opinions (CLAUDE.md §5).
