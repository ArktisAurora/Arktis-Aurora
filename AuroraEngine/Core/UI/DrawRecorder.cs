using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry.Assets;
using System.Numerics;
using System.Text;

namespace ArctisAurora.Core.UI
{
    public enum DrawKind
    {
        Glyph,
        Rect,
        Image,
        Icon
    }

    // One draw call as an export sees it, in layout pixels.
    public struct DrawItem
    {
        public DrawKind kind;

        // glyph: x is the pen, y the baseline
        public FontAsset? font;
        public int face;
        public char character;
        public float size;

        // rect and image box
        public float x, y, width, height;

        // image file and turn; an icon's name
        public string? source;
        public Quaternion rotation;

        public Vector3 color;
        public float alpha;
        public Vector4 clip;
    }

    // What one sheet of paper draws, and where the sheet is in those layout pixels.
    public readonly struct RecordedPage
    {
        public readonly List<DrawItem> items;
        public readonly LayoutRect rect;
        public readonly float ptPerPx;

        public RecordedPage(List<DrawItem> items, LayoutRect rect, float ptPerPx)
        {
            this.items = items;
            this.rect = rect;
            this.ptPerPx = ptPerPx;
        }
    }

    // How an outline goes on to a point; a curve takes three. The values are GDI's.
    [Flags]
    internal enum OutlineStep : byte
    {
        Close = 1,
        Line = 2,
        Curve = 4,
        Move = 6
    }

    // A filled shape: closed contours of lines and cubic curves.
    internal sealed class Outline
    {
        public readonly Vector2[] points;
        public readonly OutlineStep[] steps;

        // whether a contour inside another is a hole whichever way it runs
        public readonly bool isEvenOdd;

        public Outline(Vector2[] points, OutlineStep[] steps, bool isEvenOdd = false)
        {
            this.points = points;
            this.steps = steps;
            this.isEvenOdd = isEvenOdd;
        }

        // The contours in PDF's path operators, each followed by end.
        public string ToPdf(Func<Vector2, string> write, char end)
        {
            StringBuilder path = new StringBuilder();
            for (int i = 0; i < points.Length; i++)
            {
                switch (steps[i] & ~OutlineStep.Close)
                {
                    case OutlineStep.Move: path.Append(write(points[i])).Append(" m").Append(end); break;
                    case OutlineStep.Line: path.Append(write(points[i])).Append(" l").Append(end); break;
                    default:
                        path.Append($"{write(points[i])} {write(points[i + 1])} {write(points[i + 2])} c").Append(end);
                        i += 2;
                        break;
                }
                if ((steps[i] & OutlineStep.Close) != 0) path.Append('h').Append(end);
            }
            return path.ToString();
        }

        #region ---- icons ----
        // A bullet or an arrow's head from the default set's svg geometry in its 24-unit box; null for any other icon.
        public static Outline? OfIcon(string? name) => name switch
        {
            "bullet-disc" => Circles(10f),
            "bullet-circle" => Circles(10f, 6f),
            "bullet-square" => Polygons(4, 3f, 3f, 21f, 3f, 21f, 21f, 3f, 21f),
            "bullet-square-outline" => Polygons(4, 3f, 3f, 21f, 3f, 21f, 21f, 3f, 21f, 7.5f, 7.5f, 16.5f, 7.5f, 16.5f, 16.5f, 7.5f, 16.5f),
            "bullet-triangle" => Polygons(3, 12f, 2f, 22.4f, 20f, 1.6f, 20f),
            "bullet-triangle-outline" => Polygons(3, 12f, 2f, 22.4f, 20f, 1.6f, 20f, 12f, 9.5f, 16.2f, 16.5f, 7.8f, 16.5f),
            "chevron-right" => Polygons(6, 9f, 5f, 16f, 12f, 9f, 19f, 7f, 17f, 12f, 12f, 7f, 7f),
            _ => null
        };

        // Polygons of so many corners each, one inside another.
        private static Outline Polygons(int corners, params float[] p)
        {
            Vector2[] points = new Vector2[p.Length / 2];
            OutlineStep[] steps = new OutlineStep[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                points[i] = new Vector2(p[i * 2], p[i * 2 + 1]);
                int corner = i % corners;
                steps[i] = corner == 0 ? OutlineStep.Move : corner == corners - 1 ? OutlineStep.Line | OutlineStep.Close : OutlineStep.Line;
            }
            return new Outline(points, steps, points.Length > corners);
        }

        // Circles about the middle of the box, one inside another.
        private static Outline Circles(params float[] radii)
        {
            Vector2[] points = new Vector2[radii.Length * 13];
            OutlineStep[] steps = new OutlineStep[points.Length];
            Vector2 centre = new Vector2(12f, 12f);
            int at = 0;
            foreach (float r in radii)
            {
                float k = 0.5523f * r;
                Vector2 across = new Vector2(1f, 0f);
                points[at] = centre + across * r;
                steps[at++] = OutlineStep.Move;
                for (int quarter = 0; quarter < 4; quarter++)
                {
                    Vector2 next = new Vector2(-across.Y, across.X);
                    points[at] = centre + across * r + next * k;
                    steps[at++] = OutlineStep.Curve;
                    points[at] = centre + across * k + next * r;
                    steps[at++] = OutlineStep.Curve;
                    points[at] = centre + next * r;
                    steps[at++] = OutlineStep.Curve;
                    across = next;
                }
                steps[at - 1] |= OutlineStep.Close;
            }
            return new Outline(points, steps, radii.Length > 1);
        }
        #endregion
    }

    // Collects what a subtree draws while it is UIEngine.recorder, in place of quads.
    public sealed class DrawRecorder
    {
        public readonly List<DrawItem> items = new List<DrawItem>();

        public void Glyph(FontAsset font, int face, char character, float size, float pen, float baseline, uint paint, float alpha, Vector4 clip) =>
            items.Add(new DrawItem
            {
                kind = DrawKind.Glyph, font = font, face = face, character = character, size = size,
                x = pen, y = baseline, color = Palettes.ColorOf(paint), alpha = alpha, clip = clip
            });

        public void Rect(float x, float y, float width, float height, uint paint, float alpha, Vector4 clip) =>
            items.Add(new DrawItem
            {
                kind = DrawKind.Rect, x = x, y = y, width = width, height = height,
                color = Palettes.ColorOf(paint), alpha = alpha, clip = clip
            });

        public void Image(string source, LayoutRect box, Vector2 size, Quaternion rotation, float alpha, Vector4 clip) =>
            items.Add(new DrawItem
            {
                kind = DrawKind.Image, source = source, rotation = rotation, alpha = alpha, clip = clip,
                x = box.x + (box.width - size.X) * 0.5f, y = box.y + (box.height - size.Y) * 0.5f, width = size.X, height = size.Y
            });

        // An icon by name over its artwork box.
        public void Icon(string name, LayoutRect box, uint paint, float alpha, Vector4 clip) =>
            items.Add(new DrawItem
            {
                kind = DrawKind.Icon, source = name, x = box.x, y = box.y, width = box.width, height = box.height,
                color = Palettes.ColorOf(paint), alpha = alpha, clip = clip
            });
    }
}
