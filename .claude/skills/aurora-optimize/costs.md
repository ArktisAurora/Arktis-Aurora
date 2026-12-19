# Costs and math rewrites

Reference for `SKILL.md` §2–§4. Every figure is approximate: order-of-magnitude numbers for this machine's cores
from public measurements (instruction tables, published cache benchmarks), not measured here. They rank
candidates; they never make a claim. A claim is a measurement (`aurora-perf`).

## This machine
AMD Ryzen 9 9900X (Zen 5): 12 cores on two 6-core dies, boost ~5.6 GHz, full-width AVX-512 (a Vector512 op is
not split into two 256-bit halves). Work at ~5 GHz: 1 cycle ≈ 0.2 ns, 1 ms ≈ 5 M cycles, the 3.3 ms frame ≈ 16 M
cycles.

| Level | Size | Latency (cycles) | Bandwidth, one core (bytes/cycle) |
|---|---|---|---|
| L1 data | 48 KB per core | ~4–5 | ~128 |
| L2 | 1 MB per core | ~14 | ~64 |
| L3 | 32 MB per die, 64 MB total | ~50 | ~32 |
| RAM | — | ~400 (~80 ns) | ~12 (~60 GB/s, the whole chip) |

- A cache line is 64 bytes. Reading one byte loads the whole line; a stride of 64 bytes or more pays a line per
  element.
- Sequential access is prefetched and runs at bandwidth. Random access pays latency per touch: L3's once the
  data outgrows L2, RAM's once it outgrows L3. ~40,000 dependent RAM misses fill a whole frame.

## Operations
| Operation | Latency (cycles) | Independent ones | Note |
|---|---|---|---|
| int add, sub, and, or, xor, shift, compare | 1 | 4–6 per cycle | |
| int multiply | 3 | 1–2 per cycle | |
| int divide, `%` | ~10–20 | one per ~6 cycles | a constant divisor is already a multiply (the JIT does it) |
| float add | ~2–3 | 2 per cycle | |
| float multiply, fused multiply-add | ~3–4 | 2 per cycle | the JIT never fuses on its own |
| float divide | ~10–11 | one per ~3–4 cycles | double ~13 |
| float square root | ~14 | one per ~5 cycles | double ~20 |
| `MathF.Sin`, `Cos`, `Exp`, `Log`, `Pow`, `Atan2` | ~20–100 | | a library call, not an instruction |
| branch, predicted | ~0–1 | | |
| branch, mispredicted | ~15 | | a random 50/50 branch averages ~7 |
| call that inlines | 0 | | |
| virtual or interface call | ~2–5 predicted, ~15+ not | | its real cost is the inlining and vectorizing it blocks |
| array bounds check | ~1 | | blocks vectorizing; dropped when the loop runs to `.Length` (`aurora-code` 38) |
| small allocation | ~10–20 ns plus zeroing | | the real cost is the collection it brings forward: a gen0 pause runs from tens of µs to over a ms |

Latency matters when each operation waits on the one before (a chain); the independent column matters when they
don't. A loop that is one long chain runs at latency, however many units the core has.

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
A data-dependent branch that goes either way at random averages ~7 cycles. `Math.Min` / `Math.Max`, a mask, or
data sorted so the branch runs one way for long stretches removes the cost. The JIT already turns simple
`if (x > max) max = x;` patterns into selects, so check its output before counting this as a saving.
