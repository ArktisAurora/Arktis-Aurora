using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Pdf;
using ArctisAurora.Core.Registry.Assets;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.Imaging;
using Arctis.Imaging;
using System.Numerics;
using System.Text;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI.Document
{
    // Lays a document out off screen and writes what it draws as a PDF, one page per sheet.
    public static class PdfExport
    {
        private static readonly LogChannel Log = LogChannel.For("Pdf");

        // layout zoom, and layout pixels to PDF points at that zoom
        public const float zoom = 4f;
        internal const float ptPerPx = 72f / 96f / zoom;

        // Writes the tree as a PDF at target; false when it has no pages.
        public static bool Export(XElement tree, string target, string title) => Export(Pages(tree), target, title);

        // Writes recorded pages as a PDF at target; false when there are none.
        internal static bool Export(RecordedPage[] pages, string target, string title)
        {
            if (pages.Length == 0) return false;

            PdfDocument pdf = Build(pages, title, out int catalog, out int info);
            pdf.Save(target, catalog, info);
            return true;
        }

        // Recorded pages as a PDF in memory.
        internal static byte[] Write(RecordedPage[] pages, string title)
        {
            using MemoryStream file = new MemoryStream();
            PdfDocument pdf = Build(pages, title, out int catalog, out int info);
            pdf.Save(file, catalog, info);
            return file.ToArray();
        }

        private static PdfDocument Build(RecordedPage[] pages, string title, out int catalog, out int info)
        {
            PdfDocument pdf = new PdfDocument();
            int pagesId = pdf.Reserve();
            int resourcesId = pdf.Reserve();
            Writer writer = new Writer(pdf);

            StringBuilder kids = new StringBuilder();
            foreach (RecordedPage recorded in pages)
            {
                byte[] content = Encoding.Latin1.GetBytes(writer.Page(in recorded));
                int contents = pdf.AddStream("", content);
                int page = pdf.Add($"<< /Type /Page /Parent {pagesId} 0 R /MediaBox [0 0 {PdfDocument.Num(recorded.rect.width * recorded.ptPerPx)} {PdfDocument.Num(recorded.rect.height * recorded.ptPerPx)}] " +
                                   $"/Resources {resourcesId} 0 R /Contents {contents} 0 R >>");
                kids.Append($"{page} 0 R ");
            }

            pdf.Set(pagesId, $"<< /Type /Pages /Kids [{kids}] /Count {pages.Length} >>");
            pdf.Set(resourcesId, writer.Resources());
            catalog = pdf.Add($"<< /Type /Catalog /Pages {pagesId} 0 R >>");
            info = pdf.Add($"<< /Title {PdfDocument.Text(title)} /Producer {PdfDocument.Text("Aurora")} >>");
            return pdf;
        }

        // What each page of the tree draws; text in the bottom margin comes last.
        internal static RecordedPage[] Pages(XElement tree)
        {
            (List<DrawItem> items, List<LayoutRect> pages, float footTop) = Record(tree);

            List<DrawItem>[] perPage = new List<DrawItem>[pages.Count];
            for (int i = 0; i < pages.Count; i++) perPage[i] = new List<DrawItem>();
            foreach (DrawItem item in items)
            {
                Vector2 at = item.kind == DrawKind.Glyph ? new Vector2(item.x, item.y) : new Vector2(item.x + item.width * 0.5f, item.y + item.height * 0.5f);
                int page = pages.FindIndex(p => at.Y >= p.y && at.Y < p.Bottom);
                if (page >= 0) perPage[page].Add(item);
            }
            for (int i = 0; i < pages.Count; i++)
            {
                float foot = pages[i].Bottom - footTop;
                perPage[i] = perPage[i].Where(item => item.kind != DrawKind.Glyph || item.y <= foot)
                                       .Concat(perPage[i].Where(item => item.kind == DrawKind.Glyph && item.y > foot)).ToList();
            }

            RecordedPage[] recorded = new RecordedPage[pages.Count];
            for (int i = 0; i < recorded.Length; i++) recorded[i] = new RecordedPage(perPage[i], pages[i], ptPerPx);
            return recorded;
        }

        // Lays the tree out at the export zoom in the print palette and records what it draws, with the bottom margin's height.
        private static (List<DrawItem> items, List<LayoutRect> pages, float footTop) Record(XElement tree)
        {
            RichTextDocument document = DocumentXml.Parse(tree);
            document.readOnly = true;
            DocumentControl view = new DocumentControl
            {
                blockSpacing = document.layout.blockSpacing,
                page = document.layout.Page,
                zoom = zoom,
                document = document,
                plainText = true,
                readOnly = true,
                paletteName = "print",
                alpha = 0f
            };
            foreach (NoteNode entry in document.blocks)
            {
                if (entry is NoteTable model)
                {
                    TableControl table = new TableControl(model);
                    table.ApplyLayout(document.layout);
                    view.AddChild(table.Hosted());
                    continue;
                }
                if (entry is NoteSealed locked)
                {
                    view.AddChild(new SealedControl(locked));
                    continue;
                }
                if (entry is NoteToc toc)
                {
                    TocControl contents = TocControl.Of(toc);
                    contents.Rebuild(document.Blocks());
                    if (contents.Entries.Length > 0) view.AddChild(contents);
                    else contents.Destroy();
                    continue;
                }
                if (entry is NoteFigure figure)
                {
                    FigureControl drawn = new FigureControl(figure);
                    drawn.HideOptions();
                    view.AddChild(drawn);
                    continue;
                }
                BlockControl block = new BlockControl((NoteBlock)entry);
                block.StartEffects();
                block.ApplyLayout(document.layout);
                view.AddChild(block);
            }

            DrawRecorder recorder = new DrawRecorder();
            try
            {
                Vector2 size = view.Measure(new Vector2(float.MaxValue, float.MaxValue));
                view.Arrange(new LayoutRect(0f, 0f, size.X, size.Y));
                UIEngine.recorder = recorder;
                UIEngine.Collect(view, Control.rootDepth);
                return (recorder.items, view.PageRects().ToList(), view.page.marginBottom * PageLayout.PxPerMm * zoom);
            }
            finally
            {
                UIEngine.recorder = null;
                view.Destroy();
            }
        }

        // The source file of one atlas face, the stamp's faces in block order; false when it cannot be found.
        internal static bool FindFace(FontAsset font, int atlasFace, out string path, out int index)
        {
            path = string.Empty;
            index = 0;
            string stampPath = Paths.Font(font.folder, font.folder + ".import.axml");
            if (!DataFiles.Exists(stampPath))
            {
                Log.Warn($"font '{font.folder}' has no import stamp, its text is left out.");
                return false;
            }

            XElement stamp = DataFiles.LoadXml(stampPath);
            XElement? entry = null;
            int at = 0;
            foreach (XElement listed in stamp.Elements("Face"))
                if (at++ == atlasFace)
                {
                    entry = listed;
                    break;
                }
            string file = (string?)entry?.Attribute("Source") ?? string.Empty;
            index = (int?)entry?.Attribute("Index") ?? 0;
            string shipped = Paths.Font(font.folder, file);
            string? found = file.Length == 0 ? null : DataFiles.Exists(shipped) ? shipped : AssetImporter.ResolveSystemFont(file) ?? Beside(stamp, file);
            if (found == null)
            {
                Log.Warn($"font '{font.folder}' face {atlasFace}: source '{file}' not found, its text is left out.");
                return false;
            }
            path = found;
            return true;
        }

        // A face file in the folder of the stamp's regular source, when that source is a full path.
        private static string? Beside(XElement stamp, string file)
        {
            string source = (string?)stamp.Attribute("Source") ?? string.Empty;
            if (!Path.IsPathRooted(source)) return null;
            string path = Path.Combine(Path.GetDirectoryName(source)!, file);
            return File.Exists(path) ? path : null;
        }

        // One file's fonts, pictures and page content.
        private sealed class Writer
        {
            // the page being written's
            private float ptPerPx;

            private readonly PdfDocument pdf;
            private readonly Dictionary<(FontAsset, int), PdfType3Font?> faces = new Dictionary<(FontAsset, int), PdfType3Font?>();
            private readonly Dictionary<string, int> pictures = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            private readonly HashSet<int> fonts = new HashSet<int>();

            // the opacities the pages set, in thousandths
            private const int opaque = 1000;
            private readonly HashSet<int> opacities = new HashSet<int>();

            public Writer(PdfDocument pdf) => this.pdf = pdf;

            // One page's content stream, items in painter order.
            public string Page(in RecordedPage recorded)
            {
                List<DrawItem> items = recorded.items;
                LayoutRect page = recorded.rect;
                ptPerPx = recorded.ptPerPx;
                StringBuilder s = new StringBuilder();
                Vector4 clip = new Vector4(float.NaN);
                bool clipped = false, inText = false;
                int font = -1;
                float size = -1f;
                Vector3 color = new Vector3(-1f);
                int opacity = opaque;

                foreach (DrawItem item in items)
                {
                    Vector4 c = new Vector4(MathF.Max(item.clip.X, page.x), MathF.Max(item.clip.Y, page.y),
                                            MathF.Min(item.clip.Z, page.Right), MathF.Min(item.clip.W, page.Bottom));
                    if (c.X >= c.Z || c.Y >= c.W) continue;

                    (int id, byte code) glyph = default;
                    if (item.kind == DrawKind.Glyph)
                    {
                        PdfType3Font? face = Face(item.font!, item.face);
                        if (face == null) continue;
                        glyph = face.Code(item.character);
                    }

                    if (c != clip)
                    {
                        if (inText) s.Append("ET\n");
                        if (clipped) s.Append("Q\n");
                        s.Append($"q {X(c.X, page)} {Y(c.W, page)} {N((c.Z - c.X) * ptPerPx)} {N((c.W - c.Y) * ptPerPx)} re W n\n");
                        clip = c;
                        clipped = true;
                        inText = false;
                        font = -1;
                        color = new Vector3(-1f);
                        opacity = opaque;
                    }

                    if (item.kind != DrawKind.Glyph && inText)
                    {
                        s.Append("ET\n");
                        inText = false;
                    }
                    if (item.kind != DrawKind.Image && item.color != color)
                    {
                        s.Append($"{N(item.color.X)} {N(item.color.Y)} {N(item.color.Z)} rg\n");
                        color = item.color;
                    }
                    int shown = (int)MathF.Round(Math.Clamp(item.alpha, 0f, 1f) * opaque);
                    if (shown != opacity)
                    {
                        s.Append($"/A{shown} gs\n");
                        opacity = shown;
                        opacities.Add(shown);
                    }

                    switch (item.kind)
                    {
                        case DrawKind.Glyph:
                            if (!inText)
                            {
                                s.Append("BT\n");
                                inText = true;
                                font = -1;
                            }
                            if (glyph.id != font || item.size != size)
                            {
                                s.Append($"/F{glyph.id} {N(item.size * ptPerPx)} Tf\n");
                                font = glyph.id;
                                size = item.size;
                                fonts.Add(glyph.id);
                            }
                            s.Append($"1 0 0 1 {X(item.x, page)} {Y(item.y, page)} Tm <{glyph.code:X2}> Tj\n");
                            break;
                        case DrawKind.Rect:
                            s.Append($"{X(item.x, page)} {Y(item.y + item.height, page)} {N(item.width * ptPerPx)} {N(item.height * ptPerPx)} re f\n");
                            break;
                        case DrawKind.Image:
                            int picture = Picture(item.source!);
                            if (picture == 0) break;
                            s.Append($"q {Placement(item, page)} cm /Im{picture} Do Q\n");
                            break;
                        case DrawKind.Icon:
                            s.Append(IconPath(item, page));
                            break;
                    }
                }

                if (inText) s.Append("ET\n");
                if (clipped) s.Append("Q\n");
                return s.ToString();
            }

            // Writes every font and names them with the pictures in one resource dictionary.
            public string Resources()
            {
                foreach (PdfType3Font? face in faces.Values) face?.Write();
                StringBuilder r = new StringBuilder("<< /ProcSet [/PDF /Text /ImageB /ImageC] /Font << ");
                foreach (int id in fonts) r.Append($"/F{id} {id} 0 R ");
                r.Append(">> /XObject << ");
                foreach (int id in pictures.Values.Where(id => id != 0)) r.Append($"/Im{id} {id} 0 R ");
                r.Append(">> ");
                if (opacities.Count > 0)
                {
                    r.Append("/ExtGState << ");
                    foreach (int opacity in opacities) r.Append($"/A{opacity} << /ca {N(opacity / (float)opaque)} >> ");
                    r.Append(">> ");
                }
                return r.Append(">>").ToString();
            }

            // The fonts of one atlas face, or null when its source file cannot be found.
            private PdfType3Font? Face(FontAsset font, int atlasFace)
            {
                if (faces.TryGetValue((font, atlasFace), out PdfType3Font? known)) return known;

                PdfType3Font? face = FindFace(font, atlasFace, out string path, out int index) ? new PdfType3Font(pdf, path, index) : null;
                faces.Add((font, atlasFace), face);
                return face;
            }

            // A picture's image object, JPEG passed through, anything else decoded with its alpha as a soft mask; 0 when unreadable.
            private int Picture(string path)
            {
                if (pictures.TryGetValue(path, out int known)) return known;

                int id = 0;
                try
                {
                    string extension = Path.GetExtension(path).ToLowerInvariant();
                    byte[] bytes = VaultFiles.ReadBytes(path);
                    bool identified = ImageCodec.TryIdentify(bytes, out ImageHeader info);
                    int bits = info.BitsPerPixel;
                    if (identified && info.Format == ImageFormat.Jpeg && extension is ".jpg" or ".jpeg" && bits is 24 or 8)
                        id = pdf.AddStream($"/Type /XObject /Subtype /Image /Width {info.Width} /Height {info.Height} " +
                                           $"/ColorSpace /{(bits == 8 ? "DeviceGray" : "DeviceRGB")} /BitsPerComponent 8 /Filter /DCTDecode",
                                           bytes, false);
                    else
                        id = Decoded(bytes);
                }
                catch (Exception e)
                {
                    Log.Warn($"picture '{path}' could not be written: {e.Message}");
                }

                pictures.Add(path, id);
                return id;
            }

            private int Decoded(byte[] bytes)
            {
                Arctis.Imaging.Image image = ImageFiles.Load(bytes);
                int width = image.Width, height = image.Height;
                byte[] pixels = image.Pixels;
                byte[] rgb = new byte[width * height * 3];
                byte[] alpha = new byte[width * height];
                bool translucent = false;
                for (int i = 0; i < alpha.Length; i++)
                {
                    rgb[i * 3] = pixels[i * 4];
                    rgb[i * 3 + 1] = pixels[i * 4 + 1];
                    rgb[i * 3 + 2] = pixels[i * 4 + 2];
                    alpha[i] = pixels[i * 4 + 3];
                    translucent |= pixels[i * 4 + 3] != 255;
                }

                string mask = translucent
                    ? $" /SMask {pdf.AddStream($"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceGray /BitsPerComponent 8", alpha)} 0 R"
                    : "";
                return pdf.AddStream($"/Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8{mask}", rgb);
            }

            // The unit square onto the picture's box, turned about its centre.
            private string Placement(DrawItem item, LayoutRect page)
            {
                float turn = -2f * MathF.Atan2(item.rotation.Z, item.rotation.W);
                float cos = MathF.Cos(turn), sin = MathF.Sin(turn);
                float w = item.width * ptPerPx, h = item.height * ptPerPx;
                float cx = (item.x + item.width * 0.5f - page.x) * ptPerPx;
                float cy = (page.Bottom - item.y - item.height * 0.5f) * ptPerPx;
                float a = cos * w, b = sin * w, c = -sin * h, d = cos * h;
                return $"{N(a)} {N(b)} {N(c)} {N(d)} {N(cx - 0.5f * (a + c))} {N(cy - 0.5f * (b + d))}";
            }

            // An icon as a filled path; null for one with no outline.
            private string? IconPath(DrawItem item, LayoutRect page)
            {
                if (Outline.OfIcon(item.source) is not Outline outline) return null;

                float u = item.width / 24f, v = item.height / 24f;
                return outline.ToPdf(p => $"{X(item.x + p.X * u, page)} {Y(item.y + p.Y * v, page)}", ' ') + (outline.isEvenOdd ? "f*\n" : "f\n");
            }

            private string X(float x, LayoutRect page) => N((x - page.x) * ptPerPx);
            private string Y(float y, LayoutRect page) => N((page.Bottom - y) * ptPerPx);
            private static string N(float value) => PdfDocument.Num(value);
        }
    }
}
