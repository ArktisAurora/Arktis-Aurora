using ArctisAurora.Core.Registry;
using System.Numerics;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.UI
{
    // Which of the three quad kinds a VulkanControl row draws.
    public enum VulkanControlType : uint
    {
        MTSDFControl,
        PanelControl,
        ImageControl
    }

    public enum HorizontalAlignment : byte
    {
        Center, Left, Right, Stretch
    }

    public enum VerticalAlignment : byte
    {
        Top, Center, Bottom, Stretch
    }

    public enum DockMode : byte
    {
        Fill, Left, Right, Top, Bottom, Unknown
    }

    // ArrangeData.flags
    [Flags]
    public enum ArrangeFlags : byte
    {
        None = 0,
        Clip = 1,
        Hidden = 2,
        MeasureDirty = 4,
        ArrangeDirty = 8,
        Remeasured = 16
    }

    // LayoutNode.kind: laid out through its own MeasureCore/ArrangeCore, or flattened into the layout walk.
    public enum LayoutNodeKind : byte
    {
        Custom,
        Single,
        Stack,
        Wrap
    }

    public struct LayoutRect
    {
        public float x;
        public float y;
        public float width;
        public float height;

        public LayoutRect(float x, float y, float width, float height)
        {
            this.x = x;
            this.y = y;
            this.width = width;
            this.height = height;
        }

        public float Right => x + width;
        public float Bottom => y + height;

        public Vector2 size => new Vector2(width, height);

        // A rect inset on all sides, clamped so it cannot invert.
        public LayoutRect Shrink(Thickness t) => new LayoutRect(
            x + t.left,
            y + t.top,
            MathF.Max(0, width - t.totalHorizontal),
            MathF.Max(0, height - t.totalVertical)
        );

        public bool Contains(Vector2 point) =>
            point.X >= x && point.X <= Right &&
            point.Y >= y && point.Y <= Bottom;

        // Strict, so a rect touching the edge of another shares no area and does not overlap.
        public bool Overlaps(LayoutRect other) =>
            x < other.Right && Right > other.x &&
            y < other.Bottom && Bottom > other.y;

        public static LayoutRect Intersect(LayoutRect a, LayoutRect b)
        {
            float rx = MathF.Max(a.x, b.x);
            float ry = MathF.Max(a.y, b.y);
            float rr = MathF.Min(a.Right, b.Right);
            float rb = MathF.Min(a.Bottom, b.Bottom);
            return new LayoutRect(rx, ry, MathF.Max(0, rr - rx), MathF.Max(0, rb - ry));
        }

        // The smallest rect holding both. A zero-area rect still contributes its corner.
        public static LayoutRect Union(LayoutRect a, LayoutRect b)
        {
            float rx = MathF.Min(a.x, b.x);
            float ry = MathF.Min(a.y, b.y);
            float rr = MathF.Max(a.Right, b.Right);
            float rb = MathF.Max(a.Bottom, b.Bottom);
            return new LayoutRect(rx, ry, rr - rx, rb - ry);
        }

        // The bounding box of this rect turned about its centre.
        public LayoutRect Turned(Quaternion rotation)
        {
            Vector2 half = new Vector2(width, height) * 0.5f;
            Vector2 extent = Vector2.Max(Vector2.Abs(Vector2.Transform(half, rotation)),
                                         Vector2.Abs(Vector2.Transform(new Vector2(half.X, -half.Y), rotation)));
            return new LayoutRect(x + half.X - extent.X, y + half.Y - extent.Y, extent.X * 2f, extent.Y * 2f);
        }

        // A point brought back from this rect turned about its centre into the rect's own frame.
        public Vector2 Unturned(Vector2 point, Quaternion rotation)
        {
            Vector2 centre = new Vector2(x + width * 0.5f, y + height * 0.5f);
            return centre + Vector2.Transform(point - centre, Quaternion.Conjugate(rotation));
        }

        public static LayoutRect Empty => new LayoutRect(0, 0, 0, 0);
        public static LayoutRect Infinite => new LayoutRect(0, 0, float.MaxValue, float.MaxValue);
    }

    [TypeConverter(typeof(ThicknessConverter))]
    public struct Thickness
    {
        public float top;
        public float right;
        public float bottom;
        public float left;

        public Thickness(float uniform)
        {
            top = right = bottom = left = uniform;
        }

        public Thickness(float horizontal, float vertical)
        {
            left = right = horizontal;
            top = bottom = vertical;
        }

        public Thickness(float top, float right, float bottom, float left)
        {
            this.top = top;
            this.right = right;
            this.bottom = bottom;
            this.left = left;
        }

        public float totalHorizontal => left + right;
        public float totalVertical => top + bottom;

        public static Thickness Zero => new Thickness(0);
    }

    // "8" | "8,4" | "1,2,3,4", one comma-separated value per Thickness constructor.
    public class ThicknessConverter : TypeConverter
    {
        public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) =>
            sourceType == typeof(string) || base.CanConvertFrom(context, sourceType);

        public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
        {
            if (value is not string text) return base.ConvertFrom(context, culture, value);

            string[] parts = text.Split(',');
            float[] sides = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                sides[i] = float.Parse(parts[i].Trim(), culture);

            return parts.Length switch
            {
                1 => new Thickness(sides[0]),
                2 => new Thickness(sides[0], sides[1]),
                4 => new Thickness(sides[0], sides[1], sides[2], sides[3]),
                _ => throw new FormatException($"Thickness \"{text}\" needs 1, 2 or 4 comma-separated values.")
            };
        }
    }

    [TypeConverter(typeof(CornerRadiiConverter))]
    public struct CornerRadii
    {
        public float topLeft;
        public float topRight;
        public float bottomLeft;
        public float bottomRight;

        public CornerRadii(float uniform)
        {
            topLeft = topRight = bottomLeft = bottomRight = uniform;
        }

        public CornerRadii(float top, float bottom)
        {
            topLeft = topRight = top;
            bottomLeft = bottomRight = bottom;
        }

        public CornerRadii(float topLeft, float topRight, float bottomLeft, float bottomRight)
        {
            this.topLeft = topLeft;
            this.topRight = topRight;
            this.bottomLeft = bottomLeft;
            this.bottomRight = bottomRight;
        }

        public Vector4 AsVector() => new Vector4(topLeft, topRight, bottomLeft, bottomRight);

        public static CornerRadii Zero => new CornerRadii(0);
    }

    // "8" | "8,4" | "1,2,3,4", one comma-separated value per CornerRadii constructor.
    public class CornerRadiiConverter : TypeConverter
    {
        public override bool CanConvertFrom(ITypeDescriptorContext? context, Type sourceType) =>
            sourceType == typeof(string) || base.CanConvertFrom(context, sourceType);

        public override object? ConvertFrom(ITypeDescriptorContext? context, CultureInfo? culture, object value)
        {
            if (value is not string text) return base.ConvertFrom(context, culture, value);

            string[] parts = text.Split(',');
            float[] corners = new float[parts.Length];
            for (int i = 0; i < parts.Length; i++)
                corners[i] = float.Parse(parts[i].Trim(), culture);

            return parts.Length switch
            {
                1 => new CornerRadii(corners[0]),
                2 => new CornerRadii(corners[0], corners[1]),
                4 => new CornerRadii(corners[0], corners[1], corners[2], corners[3]),
                _ => throw new FormatException($"CornerRadii \"{text}\" needs 1, 2 or 4 comma-separated values.")
            };
        }
    }

    // Untagged, like the alignment and dock enums — the old stack owns these [A_XSDType] names and
    // ResolveAttributes parses an enum by reflection, not through AnyXMLType.
    public enum ControlColor
    {
        red, green, blue, white, black, yellow, cyan, magenta, gray, orange, purple, brown, pink, lime, navy, teal,
    }

    public struct QuadUVs
    {
        public Vector2 uv1;
        public Vector2 uv2;
        public Vector2 uv3;
        public Vector2 uv4;
    }

    // Measure and arrange, CPU only — never mirrored to the GPU.
    [StructLayout(LayoutKind.Sequential, Pack = 1), A_XSDType("ArrangeData", "DataPools")]
    public struct ArrangeData
    {
        // authored size
        public float width;
        public float height;
        public float preferredWidth;
        public float preferredHeight;
        public float minWidth;
        public float minHeight;
        public float widthStar;
        public float heightStar;

        // authored box
        public Thickness margin;
        public Thickness padding;

        // authored placement
        public float horizontalPosition;
        public float verticalPosition;
        public byte horizontalAlignment;
        public byte verticalAlignment;
        public byte dockMode;
        public byte flags;
        public short gridColumn;
        public short gridRow;

        // context menu slide: fraction of its desired height shown
        public float reveal;

        // turn about the arranged centre, in clockwise degrees
        public float rotation;

        // arrange output
        public LayoutRect arranged;
        public LayoutRect clip;
        public Vector2 desired;
        public Vector2 measuredOffer;

        // collision cache
        public LayoutRect subtreeBounds;
    }

    // A UIElements row's place in the tree and how it lays out. The subtree is the rows [row, row + count).
    [StructLayout(LayoutKind.Sequential), A_XSDType("LayoutNode", "DataPools")]
    public struct LayoutNode
    {
        // tree range; count 0 = not sequenced yet
        public int parent;
        public int count;

        // layout
        public LayoutNodeKind kind;
        public byte axis;
        public float spacing;
    }

    // Arrange's GPU-side output, one row per drawn quad.
    [StructLayout(LayoutKind.Sequential, Pack = 1), A_XSDType("ControlGeometry", "DataPools")]
    public struct ControlGeometry
    {
        public Matrix4x4 matrix;
        public Vector4 clip;
        public Vector4 gradientRect;
    }

    // Paint, one row per drawn quad.
    [StructLayout(LayoutKind.Sequential, Pack = 1), A_XSDType("VulkanControl", "DataPools")]
    public struct VulkanControl
    {
        // textureIndex when the row samples nothing; slot 0 is a real texture
        public const uint noTexture = uint.MaxValue;

        public VulkanControlType type;
        public QuadUVs uvs;
        // paint words — see Palettes
        public uint paint;
        public float alpha;
        public uint textureIndex;
        public Vector4 cornerRadius;
        // stroke, in design pixels — against the MSDF silhouette on MTSDFControl, the rounded box otherwise
        public uint edgePaint;
        public Thickness edgeThickness;
        // length of the edge's dashes, in design pixels; 0 draws it unbroken
        public float edgeDash;
        // 0 rest, 1 hover, 2 press; blends a surface rest slot toward its next two slots
        public float state;
        // Effects table row and the engine time it started at
        public uint effect;
        public float effectStart;
    }
}
