using Arctis.Imaging;
using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Imaging;
using ArctisAurora.Core.Pdf;
using ArctisAurora.Core.Registry.Assets;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.EngineWork;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.Filing
{
    // Recorded pages on their way to a printer: on Windows drawn to it as filled shapes, elsewhere sent to lp as a PDF.
    public sealed class PrintJob
    {
        private static readonly LogChannel Log = LogChannel.For("Print");

        public static bool isOpen { get; private set; }

        private readonly RecordedPage[] pages;
        private readonly string title;
        private PrintOptions options;

        // what the pages draw with, read before the printer's thread starts
        private readonly Dictionary<(FontAsset font, int face, char character), Outline> glyphs = new Dictionary<(FontAsset, int, char), Outline>();
        private readonly Dictionary<string, Picture> pictures = new Dictionary<string, Picture>(StringComparer.OrdinalIgnoreCase);

        private PrintJob(RecordedPage[] pages, string title)
        {
            this.pages = pages;
            this.title = title;
        }

        // Prints pages on the printer picked; onFailed gets what went wrong, on the main thread. One job at a time.
        public static void Print(RecordedPage[] pages, string title, PrintOptions options, Action<string> onFailed)
        {
            if (isOpen || pages.Length == 0) return;

            PrintJob job = new PrintJob(pages, title) { options = options };
            byte[]? pdf = null;
            if (OperatingSystem.IsWindows()) job.Gather();
            else pdf = PdfExport.Write(pages, title);

            isOpen = true;
            Thread thread = new Thread(() =>
            {
                string? failure = null;
                try
                {
                    if (pdf != null) SendPdf(pdf, title, in options);
                    else job.Draw(null);
                }
                catch (Exception e)
                {
                    Log.Warn($"'{title}' was not printed: {e.Message}");
                    failure = e.Message;
                }

                Engine.Post(() =>
                {
                    isOpen = false;
                    if (failure != null) onFailed(failure);
                });
            });
            thread.IsBackground = true;
            thread.Start();
        }

        // Prints pages on a Windows printer and waits for the spooler to have them, into a file when one is given.
        public static void Send(RecordedPage[] pages, string title, PrintOptions options, string? output)
        {
            PrintJob job = new PrintJob(pages, title) { options = options };
            job.Gather();
            job.Draw(output);
        }

        // A printer's queue, through CUPS.
        private static void SendPdf(byte[] pdf, string title, in PrintOptions options)
        {
            string[] arguments =
            [
                "-d", options.printer, "-t", title, "-n", Math.Max(1, options.copies).ToString(CultureInfo.InvariantCulture),
                "-o", options.isTwoSided ? "sides=two-sided-long-edge" : "sides=one-sided",
                "-o", options.isGrey ? "print-color-mode=monochrome" : "print-color-mode=color"
            ];
            ProcessStartInfo start = new ProcessStartInfo("lp", arguments) { RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false };
            using Process process = Process.Start(start)!;
            process.StandardInput.BaseStream.Write(pdf);
            process.StandardInput.Close();
            string error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new InvalidOperationException(error.Trim());
        }

        #region ---- gathering ----
        // Reads the outlines of every glyph used and the pictures.
        private void Gather()
        {
            Dictionary<(FontAsset font, int face), HashSet<char>> used = new Dictionary<(FontAsset, int), HashSet<char>>();
            foreach (RecordedPage page in pages)
                foreach (DrawItem item in page.items)
                {
                    if (item.kind == DrawKind.Glyph)
                    {
                        (FontAsset, int) face = (item.font!, item.face);
                        if (!used.TryGetValue(face, out HashSet<char>? characters)) used.Add(face, characters = new HashSet<char>());
                        characters.Add(item.character);
                    }
                    else if (item.kind == DrawKind.Image && !pictures.ContainsKey(item.source!)) pictures.Add(item.source!, Picture.Read(item.source!));
                }

            foreach (((FontAsset font, int face), HashSet<char> characters) in used)
            {
                if (!PdfExport.FindFace(font, face, out string path, out int index)) continue;

                char[] read = new char[characters.Count];
                characters.CopyTo(read);
                Outline[] outlines = PdfType3Font.ReadOutlines(path, index, read);
                for (int i = 0; i < read.Length; i++) glyphs.Add((font, face, read[i]), outlines[i]);
            }
        }

        // A picture over white as rows of blue, green and red from the bottom up, each padded to four bytes.
        private readonly struct Picture
        {
            public readonly int width;
            public readonly int height;
            public readonly byte[] rows;

            public Picture(int width, int height)
            {
                this.width = width;
                this.height = height;
                rows = new byte[Stride * height];
            }

            private int Stride => (width * 3 + 3) & ~3;

            // No size when it cannot be read.
            public static Picture Read(string path)
            {
                try
                {
                    Image image = ImageFiles.Load(VaultFiles.ReadBytes(path));
                    Picture picture = new Picture(image.Width, image.Height);
                    byte[] pixels = image.Pixels;
                    for (int y = 0; y < picture.height; y++)
                        for (int x = 0; x < picture.width; x++)
                        {
                            int from = (y * picture.width + x) * 4;
                            int alpha = pixels[from + 3];
                            int white = 255 * (255 - alpha);
                            picture.Set(x, y, (byte)((pixels[from] * alpha + white) / 255),
                                (byte)((pixels[from + 1] * alpha + white) / 255), (byte)((pixels[from + 2] * alpha + white) / 255));
                        }
                    return picture;
                }
                catch (Exception e)
                {
                    Log.Warn($"picture '{path}' could not be printed: {e.Message}");
                    return default;
                }
            }

            private int At(int x, int y) => (height - 1 - y) * Stride + x * 3;

            private void Set(int x, int y, byte red, byte green, byte blue)
            {
                int at = At(x, y);
                rows[at] = blue;
                rows[at + 1] = green;
                rows[at + 2] = red;
            }

            // It in black and white.
            public Picture Greyed()
            {
                Picture grey = new Picture(width, height);
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int at = At(x, y);
                        byte light = (byte)MathF.Round(Grey(new Vector3(rows[at + 2], rows[at + 1], rows[at])).X);
                        grey.Set(x, y, light, light, light);
                    }
                return grey;
            }

            // It mixed with white.
            public Picture Faded(float alpha)
            {
                Picture faded = new Picture(width, height);
                for (int i = 0; i < rows.Length; i++) faded.rows[i] = (byte)(255f + (rows[i] - 255f) * alpha);
                return faded;
            }

            // It drawn as size and turned clockwise, in the box round that, white in the corners.
            public Picture Turned(Vector2 size, float turn, out Vector2 box)
            {
                float cos = MathF.Cos(turn);
                float sin = MathF.Sin(turn);
                box = new Vector2(MathF.Abs(cos) * size.X + MathF.Abs(sin) * size.Y, MathF.Abs(sin) * size.X + MathF.Abs(cos) * size.Y);
                float perUnit = MathF.Min(MathF.Max(width / size.X, height / size.Y), mostTurned / MathF.Max(box.X, box.Y));
                Picture turned = new Picture(Math.Max(1, (int)(box.X * perUnit)), Math.Max(1, (int)(box.Y * perUnit)));
                for (int y = 0; y < turned.height; y++)
                    for (int x = 0; x < turned.width; x++)
                    {
                        float fromX = (x + 0.5f) / turned.width * box.X - box.X * 0.5f;
                        float fromY = (y + 0.5f) / turned.height * box.Y - box.Y * 0.5f;
                        float u = ((cos * fromX + sin * fromY) / size.X + 0.5f) * width - 0.5f;
                        float v = ((cos * fromY - sin * fromX) / size.Y + 0.5f) * height - 0.5f;
                        int left = (int)MathF.Floor(u);
                        int top = (int)MathF.Floor(v);
                        int to = turned.At(x, y);
                        for (int channel = 0; channel < 3; channel++)
                        {
                            float above = float.Lerp(Sample(left, top, channel), Sample(left + 1, top, channel), u - left);
                            float below = float.Lerp(Sample(left, top + 1, channel), Sample(left + 1, top + 1, channel), u - left);
                            turned.rows[to + channel] = (byte)MathF.Round(float.Lerp(above, below, v - top));
                        }
                    }
                return turned;
            }

            private const float mostTurned = 4096f;

            private float Sample(int x, int y, int channel) => x < 0 || y < 0 || x >= width || y >= height ? 255f : rows[At(x, y) + channel];
        }
        #endregion

        #region ---- printer ----
        // Opens the printer with the options picked and draws the pages on it, into a file when one is given.
        private void Draw(string? output)
        {
            byte[] settings = Printers.Settings(0, in options, false)!;
            GCHandle pinned = GCHandle.Alloc(settings, GCHandleType.Pinned);
            nint dc = 0;
            try
            {
                nint mode = pinned.AddrOfPinnedObject();
                SetPaper(mode, in pages[0]);
                dc = CreateDC("WINSPOOL", options.printer, null, mode);
                if (dc == 0) throw new Win32Exception();
                Run(dc, mode, output);
            }
            finally
            {
                if (dc != 0) DeleteDC(dc);
                pinned.Free();
            }
        }

        // Draws every copy as one document, each page on paper of its own size. On two sides a copy starts on a new sheet.
        private void Run(nint dc, nint mode, string? output)
        {
            DocumentInfo info = new DocumentInfo { size = Marshal.SizeOf<DocumentInfo>(), name = title, output = output };
            if (StartDoc(dc, ref info) <= 0) throw new Win32Exception();
            try
            {
                for (int copy = 0; copy < Math.Max(1, options.copies); copy++)
                {
                    if (copy > 0 && options.isTwoSided && pages.Length % 2 == 1 && (StartPage(dc) <= 0 || EndPage(dc) <= 0)) throw new Win32Exception();
                    for (int i = 0; i < pages.Length; i++)
                    {
                        SetPaper(mode, in pages[i]);
                        if (ResetDC(dc, mode) == 0) throw new Win32Exception();
                        if (StartPage(dc) <= 0) throw new Win32Exception();
                        Draw(dc, in pages[i]);
                        if (EndPage(dc) <= 0) throw new Win32Exception();
                    }
                }
            }
            catch
            {
                AbortDoc(dc);
                throw;
            }
            if (EndDoc(dc) <= 0) throw new Win32Exception();
            Log.Info($"sent '{title}' to the printer");
        }

        // Asks for a page's paper in a DEVMODE: by name when Windows has one, else by size.
        private static void SetPaper(nint mode, in RecordedPage page)
        {
            float tenths = page.ptPerPx * 254f / 72f;
            float width = page.rect.width * tenths;
            float height = page.rect.height * tenths;
            bool isLandscape = width > height;
            if (isLandscape) (width, height) = (height, width);

            short name = userPaper;
            foreach ((short paper, float across, float down) in papers)
                if (MathF.Abs(across - width) <= paperSlack && MathF.Abs(down - height) <= paperSlack) name = paper;

            int fields = Marshal.ReadInt32(mode, fieldsAt) | setsOrientation | setsPaper;
            if (name == userPaper) fields |= setsLength | setsWidth;
            else fields &= ~(setsLength | setsWidth);
            Marshal.WriteInt32(mode, fieldsAt, fields);
            Marshal.WriteInt16(mode, orientationAt, (short)(isLandscape ? 2 : 1));
            Marshal.WriteInt16(mode, paperAt, name);
            Marshal.WriteInt16(mode, lengthAt, (short)MathF.Min(short.MaxValue, MathF.Round(height)));
            Marshal.WriteInt16(mode, widthAt, (short)MathF.Min(short.MaxValue, MathF.Round(width)));
        }

        // paper Windows names, in tenths of a millimetre upright
        private const short userPaper = 256;
        private const float paperSlack = 10f;
        private static readonly (short name, float width, float height)[] papers =
        {
            (1, 2159f, 2794f), (5, 2159f, 3556f), (3, 2794f, 4318f), (7, 1842f, 2667f),
            (66, 4200f, 5940f), (8, 2970f, 4200f), (9, 2100f, 2970f), (11, 1480f, 2100f), (70, 1050f, 1480f),
            (42, 2500f, 3530f), (34, 1760f, 2500f)
        };
        #endregion

        #region ---- drawing ----
        // units to a device pixel, so a curve's points fall between pixels
        private const int fine = 8;

        // One page's items in painter order, made smaller when the paper is smaller than the page.
        private void Draw(nint dc, in RecordedPage recorded)
        {
            LayoutRect page = recorded.rect;
            float perPxX = recorded.ptPerPx / 72f * GetDeviceCaps(dc, dpiAcross);
            float perPxY = recorded.ptPerPx / 72f * GetDeviceCaps(dc, dpiDown);
            float fit = MathF.Min(GetDeviceCaps(dc, paperWidth) / (page.width * perPxX), GetDeviceCaps(dc, paperHeight) / (page.height * perPxY));
            if (fit < 0.99f)
            {
                perPxX *= fit;
                perPxY *= fit;
            }

            SetMapMode(dc, anisotropic);
            SetWindowExtEx(dc, fine, fine, 0);
            SetViewportExtEx(dc, 1, 1, 0);
            SetViewportOrgEx(dc, -GetDeviceCaps(dc, offsetAcross), -GetDeviceCaps(dc, offsetDown), 0);
            SetStretchBltMode(dc, halftone);

            Point At(float x, float y) => new Point((int)MathF.Round((x - page.x) * perPxX * fine), (int)MathF.Round((y - page.y) * perPxY * fine));
            int SnapX(float x) => (int)MathF.Round((x - page.x) * perPxX) * fine;
            int SnapY(float y) => (int)MathF.Round((y - page.y) * perPxY) * fine;

            Vector4 clip = new Vector4(float.NaN);
            bool isClipped = false;
            bool inText = false;
            float baseline = 0f;
            uint textColor = 0;

            // fills the line of text gathered so far
            void EndText()
            {
                if (!inText) return;
                inText = false;
                EndPath(dc);
                Fill(dc, textColor, winding);
            }

            foreach (DrawItem item in recorded.items)
            {
                Vector4 c = new Vector4(MathF.Max(item.clip.X, page.x), MathF.Max(item.clip.Y, page.y),
                                        MathF.Min(item.clip.Z, page.Right), MathF.Min(item.clip.W, page.Bottom));
                if (c.X >= c.Z || c.Y >= c.W) continue;

                uint color = OverWhite(options.isGrey ? Grey(item.color) : item.color, item.alpha);
                if (c != clip || item.kind != DrawKind.Glyph || color != textColor || item.y != baseline) EndText();
                if (c != clip)
                {
                    if (isClipped) RestoreDC(dc, -1);
                    SaveDC(dc);
                    IntersectClipRect(dc, SnapX(c.X), SnapY(c.Y), SnapX(c.Z), SnapY(c.W));
                    clip = c;
                    isClipped = true;
                }

                switch (item.kind)
                {
                    case DrawKind.Glyph:
                        if (!glyphs.TryGetValue((item.font!, item.face, item.character), out Outline? glyph) || glyph.points.Length == 0) break;
                        if (!inText)
                        {
                            BeginPath(dc);
                            inText = true;
                            baseline = item.y;
                            textColor = color;
                        }
                        Trace(dc, glyph, p => At(item.x + p.X * item.size, item.y - p.Y * item.size));
                        break;
                    case DrawKind.Rect:
                        int left = SnapX(item.x);
                        int top = SnapY(item.y);
                        Rect box = new Rect(left, top, Math.Max(left + fine, SnapX(item.x + item.width)), Math.Max(top + fine, SnapY(item.y + item.height)));
                        nint brush = CreateSolidBrush(color);
                        FillRect(dc, ref box, brush);
                        DeleteObject(brush);
                        break;
                    case DrawKind.Image:
                        DrawPicture(dc, in item, At);
                        break;
                    case DrawKind.Icon:
                        if (Outline.OfIcon(item.source) is not Outline icon) break;
                        BeginPath(dc);
                        Trace(dc, icon, p => At(item.x + p.X / 24f * item.width, item.y + p.Y / 24f * item.height));
                        EndPath(dc);
                        Fill(dc, color, icon.isEvenOdd ? alternate : winding);
                        break;
                }
            }

            EndText();
            if (isClipped) RestoreDC(dc, -1);
        }

        private static void Trace(nint dc, Outline outline, Func<Vector2, Point> place)
        {
            Point[] points = new Point[outline.points.Length];
            for (int i = 0; i < points.Length; i++) points[i] = place(outline.points[i]);
            PolyDraw(dc, points, outline.steps, points.Length);
        }

        // Fills the path made last.
        private static void Fill(nint dc, uint color, int mode)
        {
            nint brush = CreateSolidBrush(color);
            nint before = SelectObject(dc, brush);
            SetPolyFillMode(dc, mode);
            FillPath(dc);
            SelectObject(dc, before);
            DeleteObject(brush);
        }

        private void DrawPicture(nint dc, in DrawItem item, Func<float, float, Point> at)
        {
            Picture picture = pictures[item.source!];
            if (picture.width == 0) return;

            Vector2 size = new Vector2(item.width, item.height);
            Vector2 centre = new Vector2(item.x, item.y) + size * 0.5f;
            float turn = 2f * MathF.Atan2(item.rotation.Z, item.rotation.W);
            if (options.isGrey) picture = picture.Greyed();
            if (item.alpha < 1f) picture = picture.Faded(MathF.Max(0f, item.alpha));
            if (MathF.Abs(MathF.Sin(turn * 0.5f)) > 0.0001f) picture = picture.Turned(size, turn, out size);

            Point from = at(centre.X - size.X * 0.5f, centre.Y - size.Y * 0.5f);
            Point to = at(centre.X + size.X * 0.5f, centre.Y + size.Y * 0.5f);
            BitmapHeader header = new BitmapHeader { size = Marshal.SizeOf<BitmapHeader>(), width = picture.width, height = picture.height, planes = 1, bits = 24 };
            StretchDIBits(dc, from.x, from.y, to.x - from.x, to.y - from.y, 0, 0, picture.width, picture.height, picture.rows, ref header, 0, sourceCopy);
        }

        // A colour in black and white.
        internal static Vector3 Grey(Vector3 color) => new Vector3(Vector3.Dot(color, new Vector3(0.299f, 0.587f, 0.114f)));

        // A colour as Windows takes it, mixed with white by its opacity.
        private static uint OverWhite(Vector3 color, float alpha)
        {
            Vector3 mixed = Vector3.Clamp(Vector3.Lerp(Vector3.One, color, Math.Clamp(alpha, 0f, 1f)), Vector3.Zero, Vector3.One) * 255f;
            return (uint)MathF.Round(mixed.X) | (uint)MathF.Round(mixed.Y) << 8 | (uint)MathF.Round(mixed.Z) << 16;
        }
        #endregion

        #region ---- Windows ----
        // DEVMODEW offsets and field bits
        private const int fieldsAt = 72;
        private const int orientationAt = 76;
        private const int paperAt = 78;
        private const int lengthAt = 80;
        private const int widthAt = 82;
        private const int setsOrientation = 0x1;
        private const int setsPaper = 0x2;
        private const int setsLength = 0x4;
        private const int setsWidth = 0x8;

        // device caps, modes and raster operation
        private const int dpiAcross = 88;
        private const int dpiDown = 90;
        private const int paperWidth = 110;
        private const int paperHeight = 111;
        private const int offsetAcross = 112;
        private const int offsetDown = 113;
        private const int anisotropic = 8;
        private const int halftone = 4;
        private const int alternate = 1;
        private const int winding = 2;
        private const uint sourceCopy = 0x00CC0020;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DocumentInfo
        {
            public int size;
            public string name;
            public string? output;
            public string? dataType;
            public int type;
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct Point
        {
            public readonly int x;
            public readonly int y;

            public Point(int x, int y)
            {
                this.x = x;
                this.y = y;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly struct Rect
        {
            public readonly int left;
            public readonly int top;
            public readonly int right;
            public readonly int bottom;

            public Rect(int left, int top, int right, int bottom)
            {
                this.left = left;
                this.top = top;
                this.right = right;
                this.bottom = bottom;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapHeader
        {
            public int size;
            public int width;
            public int height;
            public short planes;
            public short bits;
            public int compression;
            public int imageSize;
            public int perMetreAcross;
            public int perMetreDown;
            public int colorsUsed;
            public int colorsImportant;
        }

        [DllImport("gdi32.dll", EntryPoint = "CreateDCW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateDC(string driver, string device, string? port, nint mode);

        [DllImport("gdi32.dll", EntryPoint = "ResetDCW", SetLastError = true)]
        private static extern nint ResetDC(nint dc, nint mode);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(nint dc);

        [DllImport("gdi32.dll", EntryPoint = "StartDocW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int StartDoc(nint dc, ref DocumentInfo info);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int EndDoc(nint dc);

        [DllImport("gdi32.dll")]
        private static extern int AbortDoc(nint dc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int StartPage(nint dc);

        [DllImport("gdi32.dll", SetLastError = true)]
        private static extern int EndPage(nint dc);

        [DllImport("gdi32.dll")]
        private static extern int GetDeviceCaps(nint dc, int index);

        [DllImport("gdi32.dll")]
        private static extern int SetMapMode(nint dc, int mode);

        [DllImport("gdi32.dll")]
        private static extern bool SetWindowExtEx(nint dc, int x, int y, nint before);

        [DllImport("gdi32.dll")]
        private static extern bool SetViewportExtEx(nint dc, int x, int y, nint before);

        [DllImport("gdi32.dll")]
        private static extern bool SetViewportOrgEx(nint dc, int x, int y, nint before);

        [DllImport("gdi32.dll")]
        private static extern int SetStretchBltMode(nint dc, int mode);

        [DllImport("gdi32.dll")]
        private static extern int SaveDC(nint dc);

        [DllImport("gdi32.dll")]
        private static extern bool RestoreDC(nint dc, int saved);

        [DllImport("gdi32.dll")]
        private static extern int IntersectClipRect(nint dc, int left, int top, int right, int bottom);

        [DllImport("gdi32.dll")]
        private static extern bool BeginPath(nint dc);

        [DllImport("gdi32.dll")]
        private static extern bool EndPath(nint dc);

        [DllImport("gdi32.dll")]
        private static extern bool FillPath(nint dc);

        [DllImport("gdi32.dll")]
        private static extern int SetPolyFillMode(nint dc, int mode);

        [DllImport("gdi32.dll")]
        private static extern bool PolyDraw(nint dc, [In] Point[] points, [In] OutlineStep[] steps, int count);

        [DllImport("gdi32.dll")]
        private static extern nint CreateSolidBrush(uint color);

        [DllImport("gdi32.dll")]
        private static extern nint SelectObject(nint dc, nint item);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(nint item);

        [DllImport("user32.dll")]
        private static extern int FillRect(nint dc, ref Rect rect, nint brush);

        [DllImport("gdi32.dll")]
        private static extern int StretchDIBits(nint dc, int x, int y, int width, int height, int fromX, int fromY, int fromWidth, int fromHeight,
            [In] byte[] bits, ref BitmapHeader header, uint usage, uint operation);
        #endregion
    }
}
