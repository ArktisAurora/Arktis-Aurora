using ArctisAurora.Core.Diagnostics;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.Filing
{
    // What was picked for one print.
    public struct PrintOptions
    {
        public string printer;
        public int copies;
        public bool isGrey;
        public bool isTwoSided;

        // the driver's own settings as its window left them, Windows only; null is the printer's defaults
        public byte[]? driver;
    }

    // The printers of this computer and what they can do: Windows' spooler, CUPS elsewhere.
    public static class Printers
    {
        private static readonly LogChannel Log = LogChannel.For("Print");

        // Every printer's name, the default one first.
        public static string[] Names()
        {
            try
            {
                List<string> names = OperatingSystem.IsWindows() ? WindowsNames(out string first) : CupsNames(out first);
                int at = names.IndexOf(first);
                if (at > 0)
                {
                    names.RemoveAt(at);
                    names.Insert(0, first);
                }
                return names.ToArray();
            }
            catch (Win32Exception e)
            {
                Log.Warn($"the printers could not be listed: {e.Message}");
                return Array.Empty<string>();
            }
        }

        // Whether a printer prints in colour, and on both sides.
        public static void Abilities(string printer, out bool hasColour, out bool hasTwoSides)
        {
            if (OperatingSystem.IsWindows())
            {
                hasColour = DeviceCapabilities(printer, null, colourDevice, 0, 0) == 1;
                hasTwoSides = DeviceCapabilities(printer, null, duplex, 0, 0) == 1;
                return;
            }

            string options = string.Empty;
            try
            {
                options = Output("lpoptions", "-p", printer, "-l");
            }
            catch (Win32Exception e)
            {
                Log.Warn($"what '{printer}' can do could not be read: {e.Message}");
            }
            hasColour = options.Contains("RGB") || options.Contains("CMYK") || options.Contains("Color ");
            hasTwoSides = options.Contains("Duplex/") || options.Contains("sides/");
        }

        // The driver's own settings window over owner, Windows only; false when it was cancelled. It blocks, so never on the main thread.
        internal static bool AskDriver(nint owner, ref PrintOptions options)
        {
            byte[]? picked = Settings(owner, in options, true);
            if (picked == null) return false;

            options.driver = picked;
            options.isGrey = BitConverter.ToInt16(picked, colourAt) == mono;
            options.isTwoSided = BitConverter.ToInt16(picked, sidesAt) > oneSide;
            return true;
        }

        // A printer's DEVMODE with the options in it; null when its window was cancelled.
        internal static byte[]? Settings(nint owner, in PrintOptions options, bool isAsking)
        {
            if (!OpenPrinter(options.printer, out nint printer, 0)) throw new Win32Exception();
            try
            {
                int size = DocumentProperties(0, printer, options.printer, null, null, 0);
                if (size <= 0) throw new Win32Exception();

                byte[] mode = new byte[size];
                if (options.driver != null && options.driver.Length == size) options.driver.CopyTo(mode, 0);
                else if (DocumentProperties(0, printer, options.printer, mode, null, outBuffer) < 0) throw new Win32Exception();

                // copies are made by the job, so every printer can
                int fields = BitConverter.ToInt32(mode, fieldsAt) | setsColour | setsSides | setsCopies;
                BitConverter.TryWriteBytes(mode.AsSpan(fieldsAt), fields);
                BitConverter.TryWriteBytes(mode.AsSpan(copiesAt), (short)1);
                BitConverter.TryWriteBytes(mode.AsSpan(colourAt), options.isGrey ? mono : colour);
                short sides = BitConverter.ToInt16(mode, sidesAt);
                if (options.isTwoSided != sides > oneSide) BitConverter.TryWriteBytes(mode.AsSpan(sidesAt), options.isTwoSided ? longEdge : oneSide);

                byte[] merged = new byte[size];
                int result = DocumentProperties(owner, printer, options.printer, merged, mode, inBuffer | outBuffer | (isAsking ? inPrompt : 0));
                if (result < 0) throw new Win32Exception();
                return result == accepted ? merged : null;
            }
            finally
            {
                ClosePrinter(printer);
            }
        }

        #region ---- CUPS ----
        private static List<string> CupsNames(out string first)
        {
            string line = Output("lpstat", "-d");
            int colon = line.LastIndexOf(':');
            first = colon >= 0 ? line[(colon + 1)..].Trim() : string.Empty;

            string[] lines = Output("lpstat", "-e").Split('\n');
            List<string> names = new List<string>(lines.Length);
            foreach (string name in lines)
                if (name.Trim().Length > 0) names.Add(name.Trim());
            return names;
        }

        private static string Output(string program, params string[] arguments)
        {
            using Process process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, UseShellExecute = false })!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output;
        }
        #endregion

        #region ---- Windows ----
        private static List<string> WindowsNames(out string first)
        {
            int length = 0;
            GetDefaultPrinter(null, ref length);
            char[] name = new char[Math.Max(1, length)];
            first = length > 0 && GetDefaultPrinter(name, ref length) ? new string(name, 0, Math.Max(0, length - 1)) : string.Empty;

            EnumPrinters(localPrinters | connections, null, 4, 0, 0, out int size, out _);
            List<string> names = new List<string>();
            if (size == 0) return names;

            nint buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!EnumPrinters(localPrinters | connections, null, 4, buffer, size, out _, out int count)) throw new Win32Exception();
                for (int i = 0; i < count; i++)
                    if (Marshal.PtrToStringUni(Marshal.ReadIntPtr(buffer, i * 3 * nint.Size)) is string printer) names.Add(printer);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            return names;
        }

        private const int localPrinters = 2;
        private const int connections = 4;
        private const short duplex = 7;
        private const short colourDevice = 32;

        // DocumentProperties' modes and answer
        private const int outBuffer = 2;
        private const int inPrompt = 4;
        private const int inBuffer = 8;
        private const int accepted = 1;

        // DEVMODEW offsets, field bits and values
        private const int fieldsAt = 72;
        private const int copiesAt = 86;
        private const int colourAt = 92;
        private const int sidesAt = 94;
        private const int setsCopies = 0x100;
        private const int setsColour = 0x800;
        private const int setsSides = 0x1000;
        private const short mono = 1;
        private const short colour = 2;
        private const short oneSide = 1;
        private const short longEdge = 2;

        [DllImport("winspool.drv", EntryPoint = "EnumPrintersW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool EnumPrinters(int kinds, string? server, int level, nint buffer, int size, out int needed, out int count);

        [DllImport("winspool.drv", EntryPoint = "GetDefaultPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetDefaultPrinter([Out] char[]? name, ref int length);

        [DllImport("winspool.drv", EntryPoint = "DeviceCapabilitiesW", CharSet = CharSet.Unicode)]
        private static extern int DeviceCapabilities(string printer, string? port, short ability, nint output, nint mode);

        [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool OpenPrinter(string name, out nint printer, nint defaults);

        [DllImport("winspool.drv")]
        private static extern bool ClosePrinter(nint printer);

        [DllImport("winspool.drv", EntryPoint = "DocumentPropertiesW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int DocumentProperties(nint window, nint printer, string name, [Out] byte[]? output, [In] byte[]? input, int mode);
        #endregion
    }
}
