# Costs and math rewrites

Reference for `SKILL.md` §2–§4. These figures rank candidates; they never make a claim. A claim is a measurement
(`aurora-perf`).

Work from the section of the CPU you are on: a capture's header and `bench.sh` both print its name. A CPU without a
section gets one from `bash .claude/skills/aurora-optimize/bench/bench.sh --costs`, which takes about ten seconds;
run it with nothing else busy.

## Machines

### AMD Ryzen 7 7435HS, the laptop — measured
8 cores, no AVX-512. `bench.sh --costs`, 2026-12-22, .NET 10.0.12, two runs within 5% of each other. It ran at
4.5 GHz: 1 cycle ≈ 0.22 ns, 1 ms ≈ 4.5 M cycles, the 3.3 ms frame ≈ 15 M cycles. The clock drops to 3 GHz and below
when the laptop is warm or busy, so use the one your own run prints.

| Level | Size | Latency, cycles (ns) | Reading in order, bytes/cycle |
|---|---|---|---|
| L1 data | 32 KB per core | 5 (1.1) | 32 |
| L2 | 512 KB per core | 13 (2.9) | 32 |
| L3 | 16 MB | 53–56 (12) | 25 |
| RAM | — | ~530 (116–120) | ~7 (~31 GB/s) |

### AMD Ryzen 9 9900X, the desktop — public figures, not measured
12 cores (Zen 5) on two 6-core dies, boost ~5.6 GHz, full-width AVX-512 (a Vector512 op is not split into two 256-bit
halves). Work at ~5 GHz: 1 cycle ≈ 0.2 ns, 1 ms ≈ 5 M cycles, the 3.3 ms frame ≈ 16 M cycles.

| Level | Size | Latency, cycles | Bandwidth, one core, bytes/cycle |
|---|---|---|---|
| L1 data | 48 KB per core | ~4–5 | ~128 |
| L2 | 1 MB per core | ~14 | ~64 |
| L3 | 32 MB per die, 64 MB total | ~50 | ~32 |
| RAM | — | ~400 (~80 ns) | ~12 (~60 GB/s, the whole chip) |

### Both
- A cache line is 64 bytes. Reading one byte loads the whole line; a stride of 64 bytes or more pays a line per
  element.
- Sequential access is prefetched and runs at bandwidth. Random access pays latency per touch: L3's once the
  data outgrows L2, RAM's once it outgrows L3. 30,000–40,000 dependent RAM misses fill a whole frame.

## Operations
Cycles. "Waits" is an operation that needs the result of the one before; "independent" is the cost of one among many
that don't. The laptop's figures are measured, the desktop's public.

| Operation | Laptop, waits | Laptop, independent | Desktop, waits | Desktop, independent | Note |
|---|---|---|---|---|---|
| int add, sub, and, or, xor, shift, compare | 1 | — | 1 | ~0.2 | |
| int multiply | 3 | — | 3 | ~0.5–1 | |
| int divide, `%` | 10 | — | ~10–20 | ~6 | a constant divisor is already a multiply (the JIT does it) |
| float add | 3 | 0.8 in four chains | ~2–3 | ~0.5 | |
| float multiply | 3 | 1 with its load and store | ~3–4 | ~0.5 | the JIT never fuses a multiply and an add on its own |
| float divide | 11 | 3.3 | ~10–11 | ~3–4 | double costs more |
| float square root | 15 | 15 | ~14 | ~5 | .NET 10 writes `vsqrtss xmm0, xmm0, [mem]`, which waits on the last result even when the code doesn't |
| `MathF.Exp`, `Log`, `Sin` | 9, 12, 17 | | ~20–100 | | a library call, not an instruction |
| `MathF.Pow`, `Atan2` | 30, 33 | | ~20–100 | | |
| branch, mispredicted | 19 | | ~15 | | a random 50/50 branch averages half of it, plus the loop: 11 on the laptop |
| virtual call, one type | 2 with profile data, 6 without | | ~2–5 | | its real cost is the inlining and vectorizing it blocks |
| virtual call, three types at random | 16 with profile data, 26 without | | ~15+ | | |
| new object of 32 bytes | 18 (3.9 ns) | | ~10–20 ns | | the real cost is the collection it brings forward: a gen0 pause runs from tens of µs to over a ms |

- A predicted branch, a call that inlines and an array bounds check cost ~0–1. The bounds check also blocks
  vectorizing; it goes when the loop runs to `.Length` (`aurora-code` 38).
- .NET 10 keeps a small array or object that never leaves its method off the heap: a local `new int[4]` measured 0
  bytes. Count allocations from a measurement, not from the word `new`.
- A loop that is one long chain runs at the "waits" column, however many units the core has.

## SIMD lanes
| Width | `byte` | `short` | `int`, `float` | `long`, `double` |
|---|---|---|---|---|
| Vector128 | 16 | 8 | 4 | 2 |
| Vector256 | 32 | 16 | 8 | 4 |
| Vector512 | 64 | 32 | 16 | 8 |

## Math rewrites
Each pair says whether output changes. One that does is flagged in the ranking and asks first.

### Compare squares, not distances
Output: the same decision, except within one rounding step of the boundary.
```csharp
// WRONG - a square root per pair to answer yes or no
if (MathF.Sqrt(dx * dx + dy * dy) < radius) hits++;

// RIGHT - radiusSq computed once, outside the loop
if (dx * dx + dy * dy < radiusSq) hits++;
```

### Multiply by a reciprocal
Output: can differ in the last bit.
```csharp
// WRONG - a divide per element, ~10 cycles each
for (int i = 0; i < values.Length; i++) values[i] /= scale;

// RIGHT - one divide, then multiplies
float inverse = 1f / scale;
for (int i = 0; i < values.Length; i++) values[i] *= inverse;
```

### Small integer powers and polynomials
Output: can differ in the last bit.
```csharp
// WRONG - a library call for a cube; powers recomputed: six multiplies
float cube = MathF.Pow(t, 3);
float y = a * x * x * x + b * x * x + c * x + d;

// RIGHT - multiplies; Horner form: three multiplies, three adds
float cube = t * t * t;
float y = ((a * x + b) * x + c) * x + d;
```

### Geometry without trigonometry
Output: a sign or a ratio instead of an angle — the same decision.
```csharp
// WRONG - two Atan2 calls to ask which side of a line a point is on
float turn = MathF.Atan2(py - ay, px - ax) - MathF.Atan2(by - ay, bx - ax);

// RIGHT - the sign of the 2D cross product answers it exactly
float side = (bx - ax) * (py - ay) - (by - ay) * (px - ax);
```
The same goes for angle comparisons (dot products), and for a rotation by a fixed angle, whose sine and cosine
are computed once.

### Wraparound without a divide
Output: unchanged.
```csharp
// WRONG - a divide for a ring index
slot = index % ring.Length;
cursor = (cursor + 1) % count;

// RIGHT - a mask when the length is a power of two and index is not negative; a compare otherwise
slot = index & (ring.Length - 1);
if (++cursor == count) cursor = 0;
```

### Independent accumulators
Output: changes, because the summation order does. Integer sums are unchanged.
```csharp
// WRONG - one chain: every add waits on the previous one, ~3 cycles each
float sum = 0f;
for (int i = 0; i < v.Length; i++) sum += v[i];

// RIGHT - four chains in flight at once inside one core (instruction-level, not threads)
float s0 = 0f, s1 = 0f, s2 = 0f, s3 = 0f;
int i = 0;
for (; i <= v.Length - 4; i += 4)
{
    s0 += v[i];
    s1 += v[i + 1];
    s2 += v[i + 2];
    s3 += v[i + 3];
}
for (; i < v.Length; i++) s0 += v[i];
float sum = (s0 + s1) + (s2 + s3);
```

### Closed forms and prefix sums
Output: integers unchanged; float prefix sums round differently over long runs.
```csharp
// WRONG - O(n) for a sum of a range, on every query
float height = 0f;
for (int i = from; i < to; i++) height += lineHeights[i];

// RIGHT - O(1) per query from prefix[k] = lineHeights[0] + … + lineHeights[k - 1], built once
float height = prefix[to] - prefix[from];
```

### Tables against arithmetic
A table that fits in L1 (a few KB) beats anything costing more than ~20 cycles of math. A table that spills L1
pays ~14 cycles per miss and often loses to the math it replaced.

### Branches
Output: unchanged.

A branch that goes either way at random is what costs; one that runs one way for long stretches is nearly free. On ints
in a loop, .NET 10 compiles `Math.Min` and `x > limit ? x : 0` to a branch too, with and without profile data, so
neither removes the cost. A mask, a vector or sorted data does. Clamping random ints on the laptop, per element:

| Form | cycles | ns |
|---|---|---|
| `if (x > limit) x = limit;` | 11 | 2.4 |
| `x = Math.Min(x, limit);` | 11–13 | 2.4–2.8 |
| `int over = x - limit; x = limit + (over & (over >> 31));` | 2.2 | 0.49 |
| `Vector256.Min(x, limit)` | 0.3 | 0.06 |

The mask is only right while `x - limit` cannot overflow. Look at the JIT's output (`bench.sh <dir> --asm <Method>`)
before counting on a form that is not in this table.

### Already in .NET
Part of the framework, no package. Measured on the laptop, per element:

| Instead of | Use | Output | Before → after |
|---|---|---|---|
| a loop testing each character against a set | `span.IndexOfAny(SearchValues<char>)`, the set built once | unchanged | 2.0 → 0.07 cycles, five characters, none found |
| a loop looking for one value, a run or a difference | `IndexOf`, `IndexOfAnyExcept`, `IndexOfAnyInRange`, `CommonPrefixLength`, `Count` on a span | unchanged | not measured |
| `MathF.Exp` over an array | `Vector256.Exp` | differs: 5,559 of 10,000 values from 0 to 10 | 9 → 3.8 cycles |
| `MathF.Sin` over an array | `Vector256.Sin` (also `Cos`, `Log`) | can differ; `Sin` matched on all 10,000 of the same values | 17 → 8.5 cycles |
| a `Dictionary` or `HashSet` filled once and only read | `FrozenDictionary`, `FrozenSet` | unchanged; the order of a `foreach` is not | 45 → 33 cycles, 64 string keys; slow to build |

`TensorPrimitives` is a NuGet package, so it needs the user's yes first.
