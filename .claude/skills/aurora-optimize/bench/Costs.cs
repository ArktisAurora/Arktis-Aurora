using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace AuroraBench
{
    // Measures the rows of costs.md on the machine it runs on.
    internal static class Costs
    {
        private const int n = 8192;
        private const int steps = 100_000;

        // where the pointer chase stopped, and what keeps an allocation from being removed
        private static int position;
        private static object? kept;

        private static void Main()
        {
            Bench.Start();
            Memory();
            Arithmetic();
            Branches();
            Calls();
            Rewrites();
        }

        #region Memory
        private static void Memory()
        {
            Bench.Section("one read that waits on the one before, random order");
            Chase("L1, 16 KB", 16 << 10);
            Chase("L2, 256 KB", 256 << 10);
            Chase("L3, 4 MB", 4 << 20);
            Chase("RAM, 256 MB", 256 << 20);

            Bench.Section("reading in order, per 64-byte line");
            Scan("L1, 16 KB", 16 << 10);
            Scan("L2, 256 KB", 256 << 10);
            Scan("L3, 4 MB", 4 << 20);
            Scan("RAM, 256 MB", 256 << 20);
        }

        private static void Chase(string name, int bytes)
        {
            int[] next = Ring(bytes);
            position = 0;
            Bench.Row(name, steps, () => Follow(next));
        }

        private static void Scan(string name, int bytes)
        {
            float[] v = new float[bytes / sizeof(float)];
            Array.Fill(v, 1f);
            Bench.Row(name, bytes / 64, () => SumVector256(v));
        }

        // One slot per cache line, linked into a single random loop.
        private static int[] Ring(int bytes)
        {
            int lines = bytes / 64;
            int[] order = new int[lines];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            new Random(7).Shuffle(order);

            int[] next = new int[lines * 16];
            for (int i = 0; i < order.Length; i++) next[order[i] * 16] = order[(i + 1) % lines] * 16;
            return next;
        }

        // Goes on from where the last call stopped, so a large ring is never read twice from the cache.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Follow(int[] next)
        {
            int at = position;
            for (int i = 0; i < steps; i++) at = next[at];
            position = at;
            return at;
        }
        #endregion

        #region Arithmetic
        private static void Arithmetic()
        {
            float[] v = Floats();
            float[] w = Floats();

            Bench.Section("each waits on the one before");
            Bench.Row("int multiply", n, () => IntMultiplyChain(7));
            Bench.Row("int divide", n, () => IntDivideChain(1_000_003));
            Bench.Row("float add", n, () => SumOneChain(v));
            Bench.Row("float multiply", n, () => FloatMultiplyChain(1.0000001f));
            Bench.Row("float divide", n, () => FloatDivideChain(3f));
            Bench.Row("float square root", n, () => SquareRootChain(3f));

            Bench.Section("independent, one element each");
            Bench.Row("v[i] *= k", n, () => Multiply(w, 1.0000001f));
            Bench.Row("v[i] /= k", n, () => Divide(w, 1.0000001f));
            Bench.Row("v[i] = Sqrt(v[i])", n, () => SquareRoot(w));

            Bench.Section("library math");
            Bench.Row("MathF.Sin", n, () => Sin(v));
            Bench.Row("MathF.Exp", n, () => Exp(v));
            Bench.Row("MathF.Log", n, () => Log(v));
            Bench.Row("MathF.Pow(x, 3)", n, () => Pow(v));
            Bench.Row("x * x * x", n, () => Cube(v));
            Bench.Row("MathF.Atan2", n, () => Atan2(v));
            Bench.Row("Vector256.Sin", n, () => SinVector256(v));
            Bench.Row("Vector256.Exp", n, () => ExpVector256(v));
        }

        private static float[] Floats()
        {
            Random random = new Random(3);
            float[] v = new float[n];
            for (int i = 0; i < v.Length; i++) v[i] = 0.5f + random.NextSingle();
            return v;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int IntMultiplyChain(int k)
        {
            int x = k;
            for (int i = 0; i < n; i++) x *= k;
            return x;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int IntDivideChain(int k)
        {
            int x = 1000;
            for (int i = 0; i < n; i++) x = k / x;
            return x;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FloatMultiplyChain(float k)
        {
            float x = k;
            for (int i = 0; i < n; i++) x *= k;
            return (int)x;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FloatDivideChain(float k)
        {
            float x = 1.7f;
            for (int i = 0; i < n; i++) x = k / x;
            return (int)x;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SquareRootChain(float k)
        {
            float x = k;
            for (int i = 0; i < n; i++) x = MathF.Sqrt(x);
            return (int)x;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Multiply(float[] v, float k)
        {
            for (int i = 0; i < v.Length; i++) v[i] *= k;
            return v.Length;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Divide(float[] v, float k)
        {
            for (int i = 0; i < v.Length; i++) v[i] /= k;
            return v.Length;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SquareRoot(float[] v)
        {
            for (int i = 0; i < v.Length; i++) v[i] = MathF.Sqrt(v[i]);
            return v.Length;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Sin(float[] v)
        {
            float sum = 0f;
            for (int i = 0; i < v.Length; i++) sum += MathF.Sin(v[i]);
            return (int)sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Exp(float[] v)
        {
            float sum = 0f;
            for (int i = 0; i < v.Length; i++) sum += MathF.Exp(v[i]);
            return (int)sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Log(float[] v)
        {
            float sum = 0f;
            for (int i = 0; i < v.Length; i++) sum += MathF.Log(v[i]);
            return (int)sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Pow(float[] v)
        {
            float sum = 0f;
            for (int i = 0; i < v.Length; i++) sum += MathF.Pow(v[i], 3f);
            return (int)sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Cube(float[] v)
        {
            float sum = 0f;
            for (int i = 0; i < v.Length; i++) sum += v[i] * v[i] * v[i];
            return (int)sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Atan2(float[] v)
        {
            float sum = 0f;
            for (int i = 0; i < v.Length; i++) sum += MathF.Atan2(v[i], 0.7f);
            return (int)sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SinVector256(float[] v)
        {
            Vector256<float> sum = Vector256<float>.Zero;
            for (int i = 0; i <= v.Length - 8; i += 8) sum += Vector256.Sin(Vector256.Create(v, i));
            return (int)Vector256.Sum(sum);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ExpVector256(float[] v)
        {
            Vector256<float> sum = Vector256<float>.Zero;
            for (int i = 0; i <= v.Length - 8; i += 8) sum += Vector256.Exp(Vector256.Create(v, i));
            return (int)Vector256.Sum(sum);
        }
        #endregion

        #region Branches
        private static void Branches()
        {
            // long enough that the predictor cannot learn it
            int[] random = new int[65536];
            Random source = new Random(5);
            for (int i = 0; i < random.Length; i++) random[i] = source.Next(1000);
            int[] sorted = (int[])random.Clone();
            Array.Sort(sorted);

            Bench.Section("if (x > limit) n += x");
            double missed = Bench.Row("random, half go each way", random.Length, () => AddIf(random, 500));
            double predicted = Bench.Row("sorted", sorted.Length, () => AddIf(sorted, 500));
            Console.WriteLine("one missed branch: " + ((missed - predicted) * 2.0).ToString("F1") + " ns");

            Bench.Section("the same, and a clamp, on random data");
            Bench.Row("n += x > limit ? x : 0", random.Length, () => AddSelect(random, 500));
            Bench.Row("n += x & ((limit - x) >> 31)", random.Length, () => AddMask(random, 500));
            Bench.Row("clamp, if (x > limit) x = limit", random.Length, () => ClampIf(random, 500));
            Bench.Row("clamp, Math.Min", random.Length, () => ClampMin(random, 500));
            Bench.Row("clamp, mask", random.Length, () => ClampMask(random, 500));
            Bench.Row("clamp, Vector256.Min", random.Length, () => ClampVector256(random, 500));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int AddIf(int[] v, int limit)
        {
            int total = 0;
            for (int i = 0; i < v.Length; i++)
                if (v[i] > limit) total += v[i];
            return total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int AddSelect(int[] v, int limit)
        {
            int total = 0;
            for (int i = 0; i < v.Length; i++) total += v[i] > limit ? v[i] : 0;
            return total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int AddMask(int[] v, int limit)
        {
            int total = 0;
            for (int i = 0; i < v.Length; i++) total += v[i] & ((limit - v[i]) >> 31);
            return total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ClampIf(int[] v, int limit)
        {
            int total = 0;
            for (int i = 0; i < v.Length; i++)
            {
                int x = v[i];
                if (x > limit) x = limit;
                total += x;
            }
            return total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ClampMin(int[] v, int limit)
        {
            int total = 0;
            for (int i = 0; i < v.Length; i++) total += Math.Min(v[i], limit);
            return total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ClampMask(int[] v, int limit)
        {
            int total = 0;
            for (int i = 0; i < v.Length; i++)
            {
                int over = v[i] - limit;
                total += limit + (over & (over >> 31));
            }
            return total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ClampVector256(int[] v, int limit)
        {
            Vector256<int> most = Vector256.Create(limit);
            Vector256<int> total = Vector256<int>.Zero;
            for (int i = 0; i <= v.Length - 8; i += 8) total += Vector256.Min(Vector256.Create(v, i), most);
            return Vector256.Sum(total);
        }
        #endregion

        #region Calls and allocation
        private static void Calls()
        {
            Shape[] same = new Shape[4096];
            Shape[] mixed = new Shape[4096];
            Random random = new Random(9);
            for (int i = 0; i < same.Length; i++)
            {
                same[i] = new Square();
                mixed[i] = random.Next(3) switch { 0 => new Square(), 1 => new Disc(), _ => new Line() };
            }

            Bench.Section("calls and allocation");
            Bench.Row("virtual call, one type", same.Length, () => Areas(same));
            Bench.Row("virtual call, three types at random", mixed.Length, () => Areas(mixed));
            Bench.Row("new object of 32 bytes, kept", steps, KeepObjects);
            Bench.Row("new int[4], never leaves the method", steps, LocalArrays);
        }

        private abstract class Shape
        {
            public abstract int Area(int k);
        }

        private sealed class Square : Shape
        {
            public override int Area(int k) => k * k;
        }

        private sealed class Disc : Shape
        {
            public override int Area(int k) => k * 3;
        }

        private sealed class Line : Shape
        {
            public override int Area(int k) => k;
        }

        private sealed class Node
        {
            public long a;
            public long b;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Areas(Shape[] shapes)
        {
            int total = 0;
            for (int i = 0; i < shapes.Length; i++) total += shapes[i].Area(i);
            return total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int KeepObjects()
        {
            for (int i = 0; i < steps; i++) kept = new Node();
            return 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int LocalArrays()
        {
            int total = 0;
            for (int i = 0; i < steps; i++) total += LocalArray(i);
            return total;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int LocalArray(int i)
        {
            int[] corners = new int[4];
            corners[i & 3] = i;
            return corners[0] + corners[3];
        }
        #endregion

        #region Rewrites
        private static void Rewrites()
        {
            float[] v = Floats();
            char[] text = new char[n];
            Array.Fill(text, 'a');
            SearchValues<char> stops = SearchValues.Create("<>&\"'");

            Bench.Section("summing floats, per element");
            Bench.Row("one chain", n, () => SumOneChain(v));
            Bench.Row("four chains", n, () => SumFourChains(v));
            Bench.Row("Vector256, four chains", n, () => SumVector256(v));
            if (Vector512.IsHardwareAccelerated) Bench.Row("Vector512, four chains", n, () => SumVector512(v));

            Bench.Section("finding any of five characters, per character");
            Bench.Row("loop", n, () => FindLoop(text));
            Bench.Row("IndexOfAny(SearchValues)", n, () => text.AsSpan().IndexOfAny(stops));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SumOneChain(float[] v)
        {
            float sum = 0f;
            for (int i = 0; i < v.Length; i++) sum += v[i];
            return (int)sum;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SumFourChains(float[] v)
        {
            float s0 = 0f, s1 = 0f, s2 = 0f, s3 = 0f;
            for (int i = 0; i <= v.Length - 4; i += 4)
            {
                s0 += v[i];
                s1 += v[i + 1];
                s2 += v[i + 2];
                s3 += v[i + 3];
            }
            return (int)((s0 + s1) + (s2 + s3));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SumVector256(float[] v)
        {
            Vector256<float> s0 = default, s1 = default, s2 = default, s3 = default;
            ref float first = ref MemoryMarshal.GetArrayDataReference(v);
            nuint end = (nuint)v.Length;
            for (nuint i = 0; i + 32 <= end; i += 32)
            {
                s0 += Vector256.LoadUnsafe(ref first, i);
                s1 += Vector256.LoadUnsafe(ref first, i + 8);
                s2 += Vector256.LoadUnsafe(ref first, i + 16);
                s3 += Vector256.LoadUnsafe(ref first, i + 24);
            }
            return (int)Vector256.Sum(s0 + s1 + s2 + s3);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int SumVector512(float[] v)
        {
            Vector512<float> s0 = default, s1 = default, s2 = default, s3 = default;
            ref float first = ref MemoryMarshal.GetArrayDataReference(v);
            nuint end = (nuint)v.Length;
            for (nuint i = 0; i + 64 <= end; i += 64)
            {
                s0 += Vector512.LoadUnsafe(ref first, i);
                s1 += Vector512.LoadUnsafe(ref first, i + 16);
                s2 += Vector512.LoadUnsafe(ref first, i + 32);
                s3 += Vector512.LoadUnsafe(ref first, i + 48);
            }
            return (int)Vector512.Sum(s0 + s1 + s2 + s3);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FindLoop(char[] text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '<' || c == '>' || c == '&' || c == '"' || c == '\'') return i;
            }
            return -1;
        }
        #endregion
    }
}
