using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Text;
using System.Threading;

namespace AuroraBench
{
    // Times one piece of code at a time and prints a row per piece.
    internal static class Bench
    {
        private static readonly bool tiered = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") != "0";

        // samples per row, the time one sample lasts at least, and the time spent warming up, ms
        private const int samples = 15;
        private const double sampleMs = 4.0;
        private static readonly double warmMs = tiered ? 400.0 : 40.0;

        // what results are added to, so the JIT cannot drop the work
        public static int sink;
        private static double ghz = 1.0;

        // Prints what the numbers below were taken on.
        public static void Start()
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
            const int chain = 800_000;
            ghz = 1.0 / Median(chain, () => AddChain(chain), out _, out _);

            Console.WriteLine(CpuName() + ", " + ghz.ToString("F2") + " GHz measured, .NET " + Environment.Version + ", "
                + (tiered ? "tiered JIT" : "fully optimized, no profile data"));
            Console.WriteLine("Vector128 " + Yes(Vector128.IsHardwareAccelerated) + ", Vector256 " + Yes(Vector256.IsHardwareAccelerated)
                + ", Vector512 " + Yes(Vector512.IsHardwareAccelerated));
            Console.WriteLine(string.Format("{0,-40} {1,10} {2,19} {3,8} {4,9}", "", "ns/op", "min - max", "cyc/op", "B/call"));
        }

        // Times run, which does ops operations per call, and returns the median ns of one.
        public static double Row(string name, int ops, Func<int> run)
        {
            double median = Median(ops, run, out double min, out double max);
            string spread = min.ToString("F3") + " - " + max.ToString("F3");
            Console.WriteLine(string.Format("{0,-40} {1,10:F3} {2,19} {3,8:F1} {4,9}", name, median, spread, median * ghz, Bytes(run)));
            return median;
        }

        public static void Section(string name) => Console.WriteLine("-- " + name);

        private static double Median(int ops, Func<int> run, out double min, out double max)
        {
            int calls = 0;
            long started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < warmMs || calls < 3)
            {
                sink += run();
                calls++;
            }
            double callMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds / calls;
            int perSample = Math.Max(1, (int)Math.Ceiling(sampleMs / callMs));

            Span<double> times = stackalloc double[samples];
            for (int s = 0; s < times.Length; s++)
            {
                long from = Stopwatch.GetTimestamp();
                for (int i = 0; i < perSample; i++) sink += run();
                times[s] = Stopwatch.GetElapsedTime(from).TotalNanoseconds / ((double)perSample * ops);
            }
            times.Sort();
            min = times[0];
            max = times[^1];
            return times[samples / 2];
        }

        private static long Bytes(Func<int> run)
        {
            const int calls = 10;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < calls; i++) sink += run();
            return (GC.GetAllocatedBytesForCurrentThread() - before) / calls;
        }

        // One add or xor per count, each waiting on the one before: one cycle each.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int AddChain(int count)
        {
            int x = count;
            for (int i = 0; i < count; i += 8)
            {
                x += count;
                x ^= i;
                x += count;
                x ^= i;
                x += count;
                x ^= i;
                x += count;
                x ^= i;
            }
            return x;
        }

        // The CPU's own name, or its architecture where there is none to read.
        private static string CpuName()
        {
            if (!X86Base.IsSupported) return RuntimeInformation.ProcessArchitecture.ToString();
            Span<int> name = stackalloc int[12];
            for (int leaf = 0; leaf < 3; leaf++)
            {
                (int eax, int ebx, int ecx, int edx) = X86Base.CpuId(unchecked((int)0x80000002) + leaf, 0);
                name[leaf * 4] = eax;
                name[leaf * 4 + 1] = ebx;
                name[leaf * 4 + 2] = ecx;
                name[leaf * 4 + 3] = edx;
            }
            return Encoding.ASCII.GetString(MemoryMarshal.AsBytes(name)).Trim('\0', ' ');
        }

        private static string Yes(bool value) => value ? "yes" : "no";
    }
}
