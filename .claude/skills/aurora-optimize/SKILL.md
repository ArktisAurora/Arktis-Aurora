---
name: aurora-optimize
description: Work out how to make Aurora code faster and in what order — a cost model of the hot path (how the work grows with n, operation counts, memory traffic, allocations, branches), every candidate change with its gain predicted by Amdahl's law, ranked by milliseconds saved. Use when asked to optimise / optimize, speed up or make faster a system, step, loop, codec or algorithm, when a measurement shows something over budget, when designing code that will sit on a hot path, and before proposing any performance change. Measuring is aurora-perf; writing the code is aurora-code.
---

# Planning an optimisation

An optimisation is a prediction, then a measurement that checks it. This skill makes the prediction: what the
hot path costs, every change that could cut it, what each one saves, and the order to do them in. Measuring is
`aurora-perf`; writing the code is `aurora-code`, whose rules are cited here by number and not repeated. Beside this
file: `costs.md`, what operations cost on each of our machines and the math rewrites; `bench/`, which times a few lines
of code on their own.

## Out of the ranking
- Threading of any kind — workers, `Jobs.For`, parallel loops, pipelining (`aurora-code`, Scope). A slow system
  gets faster on one core.
- `[MethodImpl(MethodImplOptions.AggressiveOptimization)]` and other JIT flags (`aurora-code` 42a).
- A change that alters output — an approximation, lower precision, a reordered float sum, `FusedMultiplyAdd`, a
  codec's bytes — is ranked but flagged, and asks before it goes into a plan. A codec byte-identical to its
  reference stays byte-identical.

## 1. Start from a measurement
From an `aurora-perf` capture of Release+`PROFILE`, 3 runs, steady-state frames only:
- T, the frame or step time being cut, p50 and p95
- per zone: ms per frame, calls per frame, worst-frame KB; counters (`#name /frame`) for the sizes
- the limit it must fit: the 3.3 ms frame (`aurora-code`, Scope), the perf test's `<Budget>`, or its row in
  `Internal/DOCUMENTATION/Spec/Engine/frame-budget.md`
- the CPU, which `summarize.ps1` prints in each thread's header. We have two, and they differ in clock, cache and
  AVX-512, so a number from one says nothing exact about the other. Use that CPU's section of `costs.md`.

A zone that covers the whole step says nothing about where inside it the time goes. Never split a zone's time by
guessing. Sample it first with `dotnet-trace` (`aurora-perf` § Split a zone), which changes no code; then, for the
regions it points at, add zones (`aurora-perf` §6), capture again, and work from those.

Code that does not exist yet has no measurement: build §2's model alone, label every number **predicted**, and
measure the first version before ranking changes to it.

## 2. Model the hot region
For each region worth ranking — about 5% of T or more, or the one the budget breaks on — write down:

| Quantity | How |
|---|---|
| n | what the work scales with — blocks, glyphs, rows, pixels — from a counter (`Profiling.Zone.Increment`) or the fixture |
| growth | the work as a function of n: O(1), O(n), O(n log n), O(n²); nested loops multiply |
| ops per inner iteration | loads, stores, cheap arithmetic; divides, square roots and library math counted apart (`costs.md`) |
| branches | the data-dependent ones, and how often each goes its less likely way |
| calls | virtual or interface calls in the loop, and any call that cannot inline |
| allocations | bytes per call; one in the frame loop is a defect before it is a cost (`aurora-code` 1) |
| bytes touched | per call, against L1 / L2 / L3 (`costs.md`), and the pattern: sequential, strided or random |

Then the bound: cycles of arithmetic against cycles of memory — bytes over the bandwidth of the level the data
lives in, or misses × latency for random access. The larger one is what a change has to cut. Vectorizing
memory-bound code saves nothing; shrinking the data of compute-bound code saves nothing.

Check the model against the measurement: its cycles at that CPU's clock (`costs.md`) should land within ~2× of the
zone's ms. If they don't, the model is missing something — the JIT tier (`aurora-perf` §5), a hidden allocation,
a call that didn't inline — and ranking on it ranks a guess.

### Time a few lines on their own
When the model needs a cost that `costs.md` doesn't have, or two forms of one loop have to be compared:

```bash
bash .claude/skills/aurora-optimize/bench/bench.sh "<scratchpad>/<name>"
```

- The folder holds only your `Program.cs`; the comment at the top of `bench.sh` shows its shape. `--ref <project>`
  reaches the repository's public types; anything internal is copied in.
- Each row gives the median ns and cycles of one operation, the lowest and highest sample, and the bytes per call.
- `--asm <Method>` prints the machine code: whether a call inlined, a branch became a select, a bounds check went, a
  loop used vectors. It is the answer to "does the JIT already do this", which is never to be guessed.
- Default is fully optimized code without profile data. `--tiered` runs the JIT as the app does and is the one to quote
  for virtual calls, which profile data makes much cheaper.
- Nothing else may be running: a build beside it slows the clock and fills the cache.
- A small benchmark has the caches and the branch predictor to itself. It ranks two forms of a loop; what the app gains
  is still measured in the app.

## 3. List the candidates
Walk the ladder for each region. It says where to look, in the order each rung usually pays; §4 ranks by
predicted saving, not by rung.

1. **Don't do the work.** Work only on what changed (pool versions, dirty marks), keep a result whose inputs did
   not change, reject the cheapest case first (`aurora-code` 40), shrink the data before the costly stage (41).
2. **Lower the growth.** A better algorithm or structure: sort once and binary-search, prefix sums for range
   queries, a dictionary for keyed lookups (`aurora-code` 10), an incremental update instead of a recompute.
3. **Use what .NET already has.** Span searches and `SearchValues` use the widest vectors the CPU has; frozen collections
   and vector math are there too: `costs.md` § Already in .NET. Nothing that needs a package.
4. **Rewrite the math.** Fewer and cheaper operations for the same result: `costs.md` § Math rewrites.
5. **Cut memory traffic.** Flat contiguous arrays (`aurora-code` 8, 9), pool columns read in order, smaller types,
   fused passes over the same data, no pointer chasing; allocations removed (`aurora-code` 1–5).
6. **Cut branches and calls.** Masks, data sorted so a branch runs one way for long stretches (`Math.Min` and `?:`
   still branch: `costs.md` § Branches), concrete types in data loops (`aurora-code` 34), bounds checks the JIT can
   drop (`aurora-code` 38).
7. **SIMD by hand.** Only once the data is contiguous (rung 5): Vector512, Vector256 and Vector128 tiers over a scalar
   fallback, each tier verified on its own. `DOTNET_EnableAVX2=0` in the environment forces the Vector128 tier. The
   laptop has no AVX-512, so a Vector512 tier is verified and timed on the desktop.

## 4. Predict and rank
For each candidate:
- **s**, the local speedup on its region, from the model: old cost ÷ new cost. Operation counts for compute-bound
  code; bytes or misses for memory-bound code; the growth ratio at the measured n for an algorithm (n² → n log n
  at n = 2,000 is ~180× before constants, not "big"); for SIMD, lanes × the share of the loop that vectorizes,
  capped by bandwidth when the loop is memory-bound.
- **p**, the region's share of T.
- **S** = 1 / ((1 − p) + p / s), the overall speedup. **Saved ms** = T · p · (1 − 1/s), the column to sort on.
- Effort (S, M, L) and whether output changes.

Rank by saved ms, biggest first; effort is shown beside it, not divided in. Two candidates on one region do not
add: apply the first to the model, recompute that region's cost and p, then predict the second.

Report it as a table (CLAUDE.md §5), labelled with the capture it came from:

| # | change | region | p | s (model) | saved ms (predicted) | S | effort | output changes |
|---|---|---|---|---|---|---|---|---|

Under it, one line on what the top rows add up to against the limit: whether doing them brings T under it, or
what is still over.

## 5. Do one, measure, re-rank
- The table feeds a CLAUDE.md §2 plan; nothing in it is a go.
- One change at a time. When it lands, measure as §1 did and put the measured saving beside the predicted one.
- A miss of more than 2× either way means the model was wrong. Find out why — memory-bound rather than
  compute-bound, the JIT, a cost outside the region — before the next row; its p came from the same model.
- Re-rank: every remaining row's p moved when T did.
- Lock the win in with a perf test (`aurora-perf` §6). Code left at its first, unprofiled pass is written up as
  **unoptimised**, with its measured ratio.
