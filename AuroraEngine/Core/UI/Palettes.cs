using ArctisAurora.Core.Animation;
using ArctisAurora.Core.Data;
using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI
{
    // One paint table slot on the GPU.
    [StructLayout(LayoutKind.Sequential), A_XSDType("GpuPaint", "DataPools")]
    public struct GpuPaint
    {
        public Vector4 color;
    }

    [A_XSDType("PaletteRole", "UI")]
    public enum PaletteRole
    {
        None, Clear,
        Ground, Surface, Chrome, Field, SubField, Line, Accent, Danger,
        Ink, MutedInk,
        Doc, Sheet, Planner, Tex, Graph, Folder,
        DocShade, SheetShade, PlannerShade, TexShade, GraphShade, FolderShade,
        DocInk, SheetInk, PlannerInk, TexInk, GraphInk, FolderInk,
        Drained, DrainedLine, Lost
    }

    // Which palette radius a control takes. TabEnd rounds only the top right.
    [A_XSDType("CornerRole", "UI")]
    public enum CornerRole
    {
        None, Row, Tab, TabEnd, Control, Popup
    }

    // Which palette accent bar a control draws: Row on the left, Tab and TabIdle on the top, Under at the foot.
    [A_XSDType("AccentRole", "UI")]
    public enum AccentRole
    {
        None, Row, Tab, TabIdle, Under
    }

    [A_XSDType("WindowCorners", "UI")]
    public enum WindowCorners
    {
        Round, Small, Square
    }

    // The four slots of a folder swatch, in block order.
    [A_XSDType("SwatchPart", "UI")]
    public enum SwatchPart
    {
        Fill, Shade, Ink, Pocket
    }

    // What a <Palette> holds as child elements.
    public interface IPaletteChild { }

    // One folder colour: a fill with the shade, ink and pocket tone drawn with it; empty where left out.
    [A_XSDType("FolderSwatch", "UI")]
    public sealed class FolderSwatch : IPaletteChild
    {
        [A_XSDElementProperty("Name", "UI", "What a folder stores to take this swatch. A palette's swatch recolours the default swatch of the same name.")]
        public string name = "";
        [A_XSDElementProperty("Fill", "UI", "The folder, as a hex code. The default swatch of the same name when left out.")]
        public string fill = "";
        [A_XSDElementProperty("Shade", "UI", "The folder's tab, as a hex code. Fill darkened when left out.")]
        public string shade = "";
        [A_XSDElementProperty("Ink", "UI", "Edges of the squares in the folder's pocket, as a hex code. The ink that reads on Fill when left out.")]
        public string ink = "";
        [A_XSDElementProperty("Pocket", "UI", "The pocket inside the folder, as a hex code. Fill darkened a little when left out.")]
        public string pocket = "";
    }

    // A fill, a shade and an ink for each file kind, in PaletteRole order from Doc; empty where left out.
    public class KindColours
    {
        internal const int kindCount = 6;

        internal static readonly string[] attributes =
        {
            "Doc", "Sheet", "Planner", "Tex", "Graph", "Folder",
            "DocShade", "SheetShade", "PlannerShade", "TexShade", "GraphShade", "FolderShade",
            "DocInk", "SheetInk", "PlannerInk", "TexInk", "GraphInk", "FolderInk"
        };

        internal readonly string[] hex = new string[kindCount * 3];

        // fills
        [A_XSDElementProperty("Doc", "UI", "Notes and documents in tiles, file browsers and graphs, as a hex code. The default set for the ground when left out.")]
        public string doc { get => hex[0]; set => hex[0] = value; }
        [A_XSDElementProperty("Sheet", "UI", "Sheets in tiles, file browsers and graphs, as a hex code. The default set for the ground when left out.")]
        public string sheet { get => hex[1]; set => hex[1] = value; }
        [A_XSDElementProperty("Planner", "UI", "Planners in tiles, file browsers and graphs, as a hex code. The default set for the ground when left out.")]
        public string planner { get => hex[2]; set => hex[2] = value; }
        [A_XSDElementProperty("Tex", "UI", "LaTeX papers in tiles, file browsers and graphs, as a hex code. The default set for the ground when left out.")]
        public string tex { get => hex[3]; set => hex[3] = value; }
        [A_XSDElementProperty("Graph", "UI", "Graphs in tiles, file browsers and graphs, as a hex code. The default set for the ground when left out.")]
        public string graph { get => hex[4]; set => hex[4] = value; }
        [A_XSDElementProperty("Folder", "UI", "Folders in tiles, file browsers and graphs, as a hex code. The default set for the ground when left out.")]
        public string folder { get => hex[5]; set => hex[5] = value; }

        // shades drawn on the fills
        [A_XSDElementProperty("DocShade", "UI", "Marks drawn on Doc, as a hex code. Doc darkened when left out.")]
        public string docShade { get => hex[6]; set => hex[6] = value; }
        [A_XSDElementProperty("SheetShade", "UI", "Marks drawn on Sheet, as a hex code. Sheet darkened when left out.")]
        public string sheetShade { get => hex[7]; set => hex[7] = value; }
        [A_XSDElementProperty("PlannerShade", "UI", "Marks drawn on Planner, as a hex code. Planner darkened when left out.")]
        public string plannerShade { get => hex[8]; set => hex[8] = value; }
        [A_XSDElementProperty("TexShade", "UI", "Marks drawn on Tex, as a hex code. Tex darkened when left out.")]
        public string texShade { get => hex[9]; set => hex[9] = value; }
        [A_XSDElementProperty("GraphShade", "UI", "Marks drawn on Graph, as a hex code. Graph darkened when left out.")]
        public string graphShade { get => hex[10]; set => hex[10] = value; }
        [A_XSDElementProperty("FolderShade", "UI", "Marks drawn on Folder, as a hex code. Folder darkened when left out.")]
        public string folderShade { get => hex[11]; set => hex[11] = value; }

        // text on the fills
        [A_XSDElementProperty("DocInk", "UI", "Text on Doc, as a hex code. The ink that reads better on it when left out.")]
        public string docInk { get => hex[12]; set => hex[12] = value; }
        [A_XSDElementProperty("SheetInk", "UI", "Text on Sheet, as a hex code. The ink that reads better on it when left out.")]
        public string sheetInk { get => hex[13]; set => hex[13] = value; }
        [A_XSDElementProperty("PlannerInk", "UI", "Text on Planner, as a hex code. The ink that reads better on it when left out.")]
        public string plannerInk { get => hex[14]; set => hex[14] = value; }
        [A_XSDElementProperty("TexInk", "UI", "Text on Tex, as a hex code. The ink that reads better on it when left out.")]
        public string texInk { get => hex[15]; set => hex[15] = value; }
        [A_XSDElementProperty("GraphInk", "UI", "Text on Graph, as a hex code. The ink that reads better on it when left out.")]
        public string graphInk { get => hex[16]; set => hex[16] = value; }
        [A_XSDElementProperty("FolderInk", "UI", "Text on Folder, as a hex code. The ink that reads better on it when left out.")]
        public string folderInk { get => hex[17]; set => hex[17] = value; }

        // a control that cannot be used
        [A_XSDElementProperty("Drained", "UI", "Text and icons of a control that cannot be used, as a hex code. The default set for the ground when left out.")]
        public string drained = "";
        [A_XSDElementProperty("DrainedLine", "UI", "Outline of a control that cannot be used, as a hex code. The default set for the ground when left out.")]
        public string drainedLine = "";

        [A_XSDElementProperty("Lost", "UI", "A tool whose result the open file's format cannot keep, as a hex code. The default set for the ground when left out.")]
        public string lost = "";

        [A_XSDElementProperty("FolderSwatch", "UI")]
        public List<FolderSwatch> swatches = new List<FolderSwatch>();

        internal void Read(XElement element)
        {
            drained = element.Attribute("Drained")?.Value ?? "";
            drainedLine = element.Attribute("DrainedLine")?.Value ?? "";
            lost = element.Attribute("Lost")?.Value ?? "";
            for (int i = 0; i < attributes.Length; i++)
                hex[i] = element.Attribute(attributes[i])?.Value ?? "";

            foreach (XElement child in element.Elements())
            {
                if (child.Name.LocalName != "FolderSwatch") continue;

                swatches.Add(new FolderSwatch
                {
                    name = child.Attribute("Name")?.Value ?? "",
                    fill = child.Attribute("Fill")?.Value ?? "",
                    shade = child.Attribute("Shade")?.Value ?? "",
                    ink = child.Attribute("Ink")?.Value ?? "",
                    pocket = child.Attribute("Pocket")?.Value ?? ""
                });
            }
        }
    }

    [A_XSDType("KindBackground", "UI")]
    public enum KindBackground
    {
        Light, Dark
    }

    // The kind colours and folder swatches a palette that leaves one out takes, one set per ground lightness.
    [A_XSDType("KindSet", "UI", AllowedChildren = typeof(FolderSwatch))]
    public sealed class KindSet : KindColours, IPaletteChild
    {
        [A_XSDElementProperty("Background", "UI", "The grounds this set colours: Light or Dark.")]
        public KindBackground background { get; set; }
    }

    [A_XSDType("Palette", "UI", AllowedChildren = typeof(IPaletteChild))]
    public sealed class PaletteDefinition : KindColours
    {
        [A_XSDElementProperty("Name", "UI", "What a control's Palette attribute calls this palette.")]
        public string name = "";

        // surfaces
        [A_XSDElementProperty("Ground", "UI", "Window background, as a hex code.")]
        public string ground = "";
        [A_XSDElementProperty("Surface", "UI", "Panels and sidebars, as a hex code.")]
        public string surface = "";
        [A_XSDElementProperty("Chrome", "UI", "Title bars, toolbars and tab strips, as a hex code.")]
        public string chrome = "";
        [A_XSDElementProperty("Field", "UI", "Input boxes, as a hex code.")]
        public string field = "";
        [A_XSDElementProperty("SubField", "UI", "Input boxes that sit on a panel or a field, as a hex code.")]
        public string subField = "";
        [A_XSDElementProperty("Line", "UI", "Separators, splitters and borders, as a hex code.")]
        public string line = "";
        [A_XSDElementProperty("Accent", "UI", "Highlights and active state, as a hex code.")]
        public string accent = "";
        [A_XSDElementProperty("Danger", "UI", "Destructive actions, as a hex code.")]
        public string danger = "";
        [A_XSDElementProperty("EdgeAccent", "UI", "Control edges, as a hex code. Accent when left out.")]
        public string edgeAccent = "";
        [A_XSDElementProperty("IdleAccent", "UI", "Accent bar of the active tab in a pane that is not focused, as a hex code. Line stepped toward its text when left out.")]
        public string idleAccent = "";

        // text
        [A_XSDElementProperty("DarkInk", "UI", "Text on light backgrounds, as a hex code.")]
        public string darkInk = "";
        [A_XSDElementProperty("LightInk", "UI", "Text on dark backgrounds, as a hex code.")]
        public string lightInk = "";

        // code block colours, optional
        [A_XSDElementProperty("Keyword", "UI", "Keywords and tag names in code blocks, as a hex code. Accent when left out.")]
        public string keyword = "";
        [A_XSDElementProperty("String", "UI", "String literals in code blocks, as a hex code. Accent when left out.")]
        public string stringLiteral = "";
        [A_XSDElementProperty("Number", "UI", "Numbers in code blocks, as a hex code. Accent when left out.")]
        public string number = "";
        [A_XSDElementProperty("Comment", "UI", "Comments in code blocks, as a hex code. Muted text when left out.")]
        public string comment = "";

        // the default kind sets, in the engine's own palette
        [A_XSDElementProperty("KindSet", "UI")]
        public List<KindSet> kindSets = new List<KindSet>();

        // derivation
        [A_XSDElementProperty("Step", "UI", "How far each hover or press step moves a colour toward its text colour, 0 to 1.")]
        public float step = 0.04f;
        [A_XSDElementProperty("Muted", "UI", "How far muted text blends toward the colour behind it, 0 to 1.")]
        public float muted = 0.24f;

        // shape
        [A_XSDElementProperty("RowRadius", "UI", "Corner radius of list and browser rows, in design-space pixels.")]
        public float rowRadius = 0f;
        [A_XSDElementProperty("TabRadius", "UI", "Top corner radius of tabs, in design-space pixels.")]
        public float tabRadius = 0f;
        [A_XSDElementProperty("ControlRadius", "UI", "Corner radius of buttons, fields and dropdowns built in code, in design-space pixels.")]
        public float controlRadius = 4f;
        [A_XSDElementProperty("PopupRadius", "UI", "Corner radius of context menus, in design-space pixels.")]
        public float popupRadius = 6f;
        [A_XSDElementProperty("RowAccentWidth", "UI", "Width of the accent bar on the current row, in design-space pixels.")]
        public float rowAccentWidth = 3f;
        [A_XSDElementProperty("TabAccentWidth", "UI", "Width of the accent bar on the active tab, in design-space pixels.")]
        public float tabAccentWidth = 2f;
        [A_XSDElementProperty("WindowCorners", "UI", "How the OS rounds the window's corners.")]
        public WindowCorners windowCorners = WindowCorners.Round;
        [A_XSDElementProperty("StateFrequency", "UI", "How fast hover and press states ease, in Hz.")]
        public float stateFrequency = 6f;
        [A_XSDElementProperty("StateDamping", "UI", "How hover and press states settle: 1 settles without overshoot, below 1 bounces.")]
        public float stateDamping = 1f;
        [A_XSDElementProperty("ThemeFade", "UI", "Seconds the app takes to fade into this palette when it is picked.")]
        public float themeFade = 0.3f;
        [A_XSDElementProperty("FolderSquareMin", "UI", "Smallest side of the squares a folder tile shows its files as, in design-space pixels.")]
        public float folderSquareMin = 10f;
        [A_XSDElementProperty("FolderOpenMin", "UI", "Least height of a folder's body when hovering opens it, in design-space pixels.")]
        public float folderOpenMin = 96f;
        [A_XSDElementProperty("FolderOpenMax", "UI", "Greatest height of a folder's body when hovering opens it, in design-space pixels; past it the squares scroll.")]
        public float folderOpenMax = 200f;

        // first slot of this palette's block in the paint table
        internal uint firstSlot;
    }

    // Loaded palettes and the paint table their colours live in. A paint word is a slot in that table,
    // an 0xRRGGBB colour with inlineBit set, or a gradient with gradientBit set.
    public static class Palettes
    {
        private static readonly Diagnostics.LogChannel Log = Diagnostics.LogChannel.For("UI");

        public const uint inlineBit = 0x80000000;
        public const uint gradientBit = 0x40000000;

        // no fill at all; the edge still draws
        public const uint clear = inlineBit | gradientBit;

        // block layout: surfaces × states, ink and muted ink per surface, the two raw inks,
        // the edge accent, the ground's ink stepped once, the four code colours, the idle accent,
        // the file kinds' fills, shades and inks, each folder swatch's four parts, then the drained ink and line and the lost ink
        public const int swatchCount = 8;
        private const uint swatchParts = 4;
        private const uint surfaceCount = 8;
        private const uint stateCount = 3;
        private const uint inkBase = surfaceCount * stateCount;
        private const uint rawInkBase = inkBase + surfaceCount * 2;
        private const uint edgeAccentSlot = rawInkBase + 2;
        private const uint inkStepSlot = edgeAccentSlot + 1;
        private const uint codeBase = inkStepSlot + 1;
        private const uint idleAccentSlot = codeBase + 4;
        private const uint fileKindBase = idleAccentSlot + 1;
        private const uint swatchBase = fileKindBase + KindColours.kindCount * 3;
        private const uint drainedBase = swatchBase + swatchCount * swatchParts;
        internal const uint blockSize = drainedBase + 3;

        // how far a fill darkens into its shade, and a swatch's into its pocket, when the palette names none
        private const float shadeDepth = 0.35f;
        private const float pocketDepth = 0.15f;

        // the contrast a worked-out ink clears against its fill
        private const float inkContrast = 4.5f;

        private static readonly Dictionary<string, PaletteDefinition> byName =
            new Dictionary<string, PaletteDefinition>(StringComparer.OrdinalIgnoreCase);
        private static readonly List<PaletteDefinition> blocks = new List<PaletteDefinition>();

        // the paint table; slot 0 is transparent black, so a zeroed row paints nothing
        public static DataPool Paints { get; private set; } = null!;

        // the table's load-time colours, which main-thread decisions read instead of the animated pool
        private static Vector4[] baked = Array.Empty<Vector4>();
        private static readonly List<Vector4> baking = new List<Vector4>();

        public static PaletteDefinition Default { get; internal set; } = null!;

        // the kinds and swatches a palette leaves out, by its ground
        private static KindSet? lightKinds;
        private static KindSet? darkKinds;

        // the swatch names every palette bakes, in block order
        private static string[] swatchNames = Array.Empty<string>();

        // Loaded palette names, in load order.
        public static IReadOnlyList<string> Names => blocks.Select(palette => palette.name).ToArray();

        public static ReadOnlySpan<string> SwatchNames => swatchNames;

        // An empty name is no palette. An unknown name is an authoring error, not a fallback.
        public static PaletteDefinition? Get(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (byName.TryGetValue(name, out PaletteDefinition palette)) return palette;
            throw new Exception($"Palette '{name}' is not defined in any Palettes/*.palette.axml.");
        }

        // Crossfades the app to a palette, then makes it the default and re-rounds every window.
        public static void Switch(PaletteDefinition to)
        {
            PaletteDefinition from = Default;
            if (to == from) return;

            Animations.FadeSlots(from.firstSlot, to.firstSlot, (int)blockSize, to.themeFade, Curve.Ease(EaseKind.CubicInOut), () =>
            {
                Default = to;
                foreach (RenderWindow window in Engine.windows.Values)
                    window.os.RoundCorners();
            });
        }

        [A_XSDActionDependency("Palettes.Set", "Console")]
        private static string Set(string name)
        {
            if (!byName.TryGetValue(name, out PaletteDefinition palette)) return $"error: no palette named {name}";
            Switch(palette);
            return "ok";
        }

        [A_XSDActionDependency("Palettes.LoadPalettes", "Bootstrap")]
        public static bool LoadPalettes()
        {
            byName.Clear();
            blocks.Clear();
            Paints = DataManager.Get("Paints");
            Paints.Rewind();
            baking.Clear();
            Put(Vector4.Zero);

            string[] files = VirtualFileSystem.EnumerateAll("XML/Documents/Palettes", "*.palette.axml");
            PaletteDefinition[] parsed = new PaletteDefinition[files.Length];
            lightKinds = null;
            darkKinds = null;
            for (int i = 0; i < files.Length; i++)
            {
                parsed[i] = Parse(DataFiles.LoadXml(files[i]));
                foreach (KindSet set in parsed[i].kindSets)
                    if (set.background == KindBackground.Light) lightKinds = set;
                    else darkKinds = set;
            }

            if (lightKinds == null || darkKinds == null)
            {
                Log.Error($"no default kind sets — a Palettes/*.palette.axml needs a <KindSet> for Light and one for Dark.");
                return false;
            }

            if (!AreSameSwatches(lightKinds, darkKinds))
            {
                Log.Error($"the default kind sets need {swatchCount} <FolderSwatch> each, with the same names in the same order.");
                return false;
            }

            string[] names = new string[swatchCount];
            for (int i = 0; i < names.Length; i++)
                names[i] = lightKinds.swatches[i].name;
            swatchNames = names;

            foreach (PaletteDefinition palette in parsed)
            {
                palette.firstSlot = (uint)Paints.Count;
                Bake(palette);
                byName[palette.name] = palette;
                blocks.Add(palette);
            }

            string chosen = SettingsRegistry.Get<UISettings>().palette.name;
            if (!byName.TryGetValue(chosen, out PaletteDefinition fallback))
            {
                Log.Error($"no palette named '{chosen}' — a tree that names no palette has nothing to paint with.");
                return false;
            }

            Default = fallback;
            baked = baking.ToArray();
            Log.Debug($"loaded {blocks.Count} palette(s) into {Paints.Count} paint slots.");
            return true;
        }

        #region ---- paint words ----
        public static uint Inline(Vector3 rgb)
        {
            uint r = (uint)MathF.Round(Math.Clamp(rgb.X, 0f, 1f) * 255f);
            uint g = (uint)MathF.Round(Math.Clamp(rgb.Y, 0f, 1f) * 255f);
            uint b = (uint)MathF.Round(Math.Clamp(rgb.Z, 0f, 1f) * 255f);
            return inlineBit | r << 16 | g << 8 | b;
        }

        public static uint Inline(string hex) => Inline(Control.HexToRGB(hex));

        public static bool IsInline(uint paint) => (paint & inlineBit) != 0;

        // The colour a word paints, as the shader reads it.
        public static Vector3 ColorOf(uint paint)
        {
            if (IsInline(paint))
                return new Vector3((paint >> 16) & 0xFF, (paint >> 8) & 0xFF, paint & 0xFF) / 255f;

            if (paint >= baked.Length) return Vector3.Zero;
            Vector4 color = baked[paint];
            return new Vector3(color.X, color.Y, color.Z);
        }
        #endregion

        #region ---- resolving ----
        // A surface role's slot: state 0 rest, 1 hover, 2 press.
        public static uint Surface(PaletteDefinition palette, PaletteRole role, uint state = 0)
            => palette.firstSlot + (uint)(role - PaletteRole.Ground) * stateCount + state;

        // The slot every unauthored edge paints with.
        public static uint EdgeAccent(PaletteDefinition palette) => palette.firstSlot + edgeAccentSlot;

        // The slot an unfocused pane's active tab bar paints with.
        public static uint IdleAccent(PaletteDefinition palette) => palette.firstSlot + idleAccentSlot;

        // A code token's slot; Plain has none.
        public static uint Code(PaletteDefinition palette, SyntaxToken token) => palette.firstSlot + codeBase + (uint)token - 1;

        // A file kind role's slot: a fill, a shade or an ink.
        public static uint FileKind(PaletteDefinition palette, PaletteRole role) => palette.firstSlot + fileKindBase + (uint)(role - PaletteRole.Doc);

        // The slot of the ink or the outline of a control that cannot be used, or the ink of one whose result is lost.
        public static uint Drained(PaletteDefinition palette, PaletteRole role) => palette.firstSlot + drainedBase + (uint)(role - PaletteRole.Drained);

        // A folder swatch's slot: its fill, shade, ink or pocket tone.
        public static uint Swatch(PaletteDefinition palette, int swatch, SwatchPart part)
            => palette.firstSlot + swatchBase + (uint)swatch * swatchParts + (uint)part;

        // A swatch's index by name; -1 when no swatch has it.
        public static int SwatchIndex(string name)
        {
            string[] names = swatchNames;
            for (int i = 0; i < names.Length; i++)
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) return i;

            return -1;
        }

        // A folder colour's shade, ink and pocket tone, worked out from its fill. The ink is the palette's ink
        // that reads better on it, or black or white when neither clears 4.5:1.
        public static void WorkOut(PaletteDefinition palette, in Vector3 fill, out Vector3 shade, out Vector3 ink, out Vector3 pocket)
        {
            Vector4 dark = baked[palette.firstSlot + rawInkBase];
            Vector4 light = baked[palette.firstSlot + rawInkBase + 1];
            WorkOut(fill, new Vector3(dark.X, dark.Y, dark.Z), new Vector3(light.X, light.Y, light.Z), out shade, out ink, out pocket);
        }

        private static void WorkOut(in Vector3 fill, in Vector3 dark, in Vector3 light, out Vector3 shade, out Vector3 ink, out Vector3 pocket)
        {
            shade = Vector3.Lerp(fill, Vector3.Zero, shadeDepth);
            pocket = Vector3.Lerp(fill, Vector3.Zero, pocketDepth);
            ink = Contrast(dark, fill) >= Contrast(light, fill) ? dark : light;
            if (Contrast(ink, fill) < inkContrast)
                ink = Contrast(Vector3.Zero, fill) >= Contrast(Vector3.One, fill) ? Vector3.Zero : Vector3.One;
        }

        // A gradient stop's role as offsets inside any palette block: its colour, and that colour stepped once.
        public static (uint rest, uint stepped) RoleOffsets(PaletteRole role)
        {
            if (role == PaletteRole.Ink) return (inkBase, inkStepSlot);
            if (role == PaletteRole.MutedInk) return (inkBase + 1, inkBase + 1);
            if (role < PaletteRole.Ground || role > PaletteRole.Danger)
                throw new Exception($"A gradient stop cannot take role {role}; only surfaces, Ink and MutedInk.");

            uint rest = (uint)(role - PaletteRole.Ground) * stateCount;
            return (rest, rest + 1);
        }

        // Text on a ground. A surface of this palette has its ink baked; any other ground picks between
        // the palette's two inks here and mixes a muted one inline.
        public static uint Ink(PaletteDefinition palette, uint ground, bool muted)
        {
            if (TryBlock(ground, out PaletteDefinition owner, out uint offset) && owner == palette && offset < inkBase)
                return palette.firstSlot + inkBase + offset / stateCount * 2 + (muted ? 1u : 0u);

            Vector3 back = ColorOf(ground);
            uint raw = palette.firstSlot + rawInkBase + (PicksDark(palette, back) ? 0u : 1u);
            if (!muted) return raw;

            return Inline(Vector3.Lerp(ColorOf(raw), back, palette.muted));
        }

        // A resting colour moved toward its text by state steps. A surface slot at rest steps inside its
        // own block; anything else is mixed inline with this palette's inks.
        public static uint Step(PaletteDefinition palette, uint rest, uint state)
        {
            if (state == 0) return rest;
            if (IsSurfaceRest(rest))
                return rest + state;

            Vector3 color = ColorOf(rest);
            Vector3 ink = ColorOf(palette.firstSlot + rawInkBase + (PicksDark(palette, color) ? 0u : 1u));
            return Inline(Vector3.Lerp(color, ink, palette.step * state));
        }

        // A surface's rest slot, whose hover and press slots follow it.
        public static bool IsSurfaceRest(uint paint)
            => TryBlock(paint, out _, out uint offset) && offset < inkBase && offset % stateCount == 0;

        // WCAG contrast ratio, 1 to 21.
        public static float Contrast(Vector3 a, Vector3 b)
        {
            float la = Luminance(a);
            float lb = Luminance(b);
            return (MathF.Max(la, lb) + 0.05f) / (MathF.Min(la, lb) + 0.05f);
        }

        private static bool PicksDark(PaletteDefinition palette, Vector3 back)
        {
            Vector4 dark = baked[palette.firstSlot + rawInkBase];
            Vector4 light = baked[palette.firstSlot + rawInkBase + 1];
            return Contrast(new Vector3(dark.X, dark.Y, dark.Z), back) >= Contrast(new Vector3(light.X, light.Y, light.Z), back);
        }

        // The block a slot sits in, and its offset inside it.
        private static bool TryBlock(uint paint, out PaletteDefinition owner, out uint offset)
        {
            owner = null!;
            offset = 0;
            if (IsInline(paint) || paint == 0) return false;

            int index = (int)((paint - 1) / blockSize);
            if (index >= blocks.Count) return false;

            owner = blocks[index];
            offset = paint - owner.firstSlot;
            return true;
        }

        private static float Luminance(Vector3 c) => 0.2126f * Linear(c.X) + 0.7152f * Linear(c.Y) + 0.0722f * Linear(c.Z);

        private static float Linear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        #endregion

        #region ---- loading ----
        internal static PaletteDefinition Parse(XElement element)
        {
            PaletteDefinition palette = new PaletteDefinition
            {
                name = (element.Attribute("Name")?.Value ?? "").Trim(),
                ground = Required(element, "Ground"),
                surface = Required(element, "Surface"),
                chrome = Required(element, "Chrome"),
                field = Required(element, "Field"),
                subField = Required(element, "SubField"),
                line = Required(element, "Line"),
                accent = Required(element, "Accent"),
                danger = Required(element, "Danger"),
                edgeAccent = element.Attribute("EdgeAccent")?.Value ?? "",
                idleAccent = element.Attribute("IdleAccent")?.Value ?? "",
                keyword = element.Attribute("Keyword")?.Value ?? "",
                stringLiteral = element.Attribute("String")?.Value ?? "",
                number = element.Attribute("Number")?.Value ?? "",
                comment = element.Attribute("Comment")?.Value ?? "",
                darkInk = Required(element, "DarkInk"),
                lightInk = Required(element, "LightInk")
            };
            if (palette.name.Contains(',')) throw new Exception($"Palette '{palette.name}' has a comma in its name.");
            palette.Read(element);

            foreach (XElement child in element.Elements())
            {
                if (child.Name.LocalName != "KindSet") continue;

                KindSet set = new KindSet { background = Enum.Parse<KindBackground>(child.Attribute("Background")?.Value ?? "") };
                set.Read(child);
                palette.kindSets.Add(set);
            }

            string step = element.Attribute("Step")?.Value;
            if (!string.IsNullOrEmpty(step)) palette.step = float.Parse(step, CultureInfo.InvariantCulture);
            string muted = element.Attribute("Muted")?.Value;
            if (!string.IsNullOrEmpty(muted)) palette.muted = float.Parse(muted, CultureInfo.InvariantCulture);

            palette.rowRadius = Optional(element, "RowRadius", palette.rowRadius);
            palette.tabRadius = Optional(element, "TabRadius", palette.tabRadius);
            palette.controlRadius = Optional(element, "ControlRadius", palette.controlRadius);
            palette.popupRadius = Optional(element, "PopupRadius", palette.popupRadius);
            palette.rowAccentWidth = Optional(element, "RowAccentWidth", palette.rowAccentWidth);
            palette.tabAccentWidth = Optional(element, "TabAccentWidth", palette.tabAccentWidth);
            palette.stateFrequency = Optional(element, "StateFrequency", palette.stateFrequency);
            palette.stateDamping = Optional(element, "StateDamping", palette.stateDamping);
            palette.themeFade = Optional(element, "ThemeFade", palette.themeFade);
            palette.folderSquareMin = Optional(element, "FolderSquareMin", palette.folderSquareMin);
            palette.folderOpenMin = Optional(element, "FolderOpenMin", palette.folderOpenMin);
            palette.folderOpenMax = Optional(element, "FolderOpenMax", palette.folderOpenMax);
            string corners = element.Attribute("WindowCorners")?.Value;
            if (!string.IsNullOrEmpty(corners)) palette.windowCorners = Enum.Parse<WindowCorners>(corners);

            return palette;
        }

        private static float Optional(XElement element, string attribute, float fallback)
        {
            string value = element.Attribute(attribute)?.Value;
            return string.IsNullOrEmpty(value) ? fallback : float.Parse(value, CultureInfo.InvariantCulture);
        }

        private static string Required(XElement element, string attribute)
        {
            string value = element.Attribute(attribute)?.Value;
            if (string.IsNullOrEmpty(value))
                throw new Exception($"Palette '{element.Attribute("Name")?.Value}' has no {attribute}.");
            return value;
        }

        // Appends one slot to the paint table.
        private static void Put(Vector4 color)
        {
            int row = Paints.Append();
            Paints.GetSpan<GpuPaint>()[row].color = color;
            baking.Add(color);
        }

        private static void Bake(PaletteDefinition palette)
        {
            Vector3 dark = Control.HexToRGB(palette.darkInk);
            Vector3 light = Control.HexToRGB(palette.lightInk);
            Vector3[] surfaces =
            {
                Control.HexToRGB(palette.ground), Control.HexToRGB(palette.surface), Control.HexToRGB(palette.chrome),
                Control.HexToRGB(palette.field), Control.HexToRGB(palette.subField), Control.HexToRGB(palette.line),
                Control.HexToRGB(palette.accent), Control.HexToRGB(palette.danger)
            };

            foreach (Vector3 color in surfaces)
            {
                Vector3 ink = Contrast(dark, color) >= Contrast(light, color) ? dark : light;
                for (uint state = 0; state < stateCount; state++)
                    Put(new Vector4(Vector3.Lerp(color, ink, palette.step * state), 1f));
            }

            foreach (Vector3 color in surfaces)
            {
                Vector3 ink = Contrast(dark, color) >= Contrast(light, color) ? dark : light;
                Put(new Vector4(ink, 1f));
                Put(new Vector4(Vector3.Lerp(ink, color, palette.muted), 1f));
            }

            Put(new Vector4(dark, 1f));
            Put(new Vector4(light, 1f));
            Put(new Vector4(Control.HexToRGB(string.IsNullOrEmpty(palette.edgeAccent) ? palette.accent : palette.edgeAccent), 1f));

            Vector3 groundInk = Contrast(dark, surfaces[0]) >= Contrast(light, surfaces[0]) ? dark : light;
            Vector3 otherInk = Contrast(dark, groundInk) >= Contrast(light, groundInk) ? dark : light;
            Put(new Vector4(Vector3.Lerp(groundInk, otherInk, palette.step), 1f));

            Vector3 codeGround = surfaces[4];
            Vector3 codeInk = Contrast(dark, codeGround) >= Contrast(light, codeGround) ? dark : light;
            Put(new Vector4(HexOr(palette.keyword, surfaces[6]), 1f));
            Put(new Vector4(HexOr(palette.stringLiteral, surfaces[6]), 1f));
            Put(new Vector4(HexOr(palette.number, surfaces[6]), 1f));
            Put(new Vector4(HexOr(palette.comment, Vector3.Lerp(codeInk, codeGround, palette.muted)), 1f));

            Vector3 lineInk = Contrast(dark, surfaces[5]) >= Contrast(light, surfaces[5]) ? dark : light;
            Put(new Vector4(HexOr(palette.idleAccent, Vector3.Lerp(surfaces[5], lineInk, palette.step * 2)), 1f));

            // file kinds: a kind left out comes whole from the default set for the ground
            KindSet defaults = groundInk == light ? darkKinds! : lightKinds!;
            Vector3[] kinds = new Vector3[KindColours.kindCount * 3];
            for (int kind = 0; kind < KindColours.kindCount; kind++)
            {
                int shade = kind + KindColours.kindCount;
                int ink = shade + KindColours.kindCount;
                if (string.IsNullOrEmpty(palette.hex[kind]))
                {
                    kinds[kind] = Control.HexToRGB(defaults.hex[kind]);
                    kinds[shade] = Control.HexToRGB(defaults.hex[shade]);
                    kinds[ink] = Control.HexToRGB(defaults.hex[ink]);
                    continue;
                }

                Vector3 fill = Control.HexToRGB(palette.hex[kind]);
                kinds[kind] = fill;
                kinds[shade] = HexOr(palette.hex[shade], Vector3.Lerp(fill, Vector3.Zero, shadeDepth));
                kinds[ink] = HexOr(palette.hex[ink], Contrast(dark, fill) >= Contrast(light, fill) ? dark : light);
            }

            foreach (Vector3 color in kinds)
                Put(new Vector4(color, 1f));

            // folder swatches: one the palette names recolours the default of that name, parts left out worked out from its fill
            string[] names = swatchNames;
            for (int i = 0; i < names.Length; i++)
            {
                FolderSwatch swatch = OwnSwatch(palette, names[i]) ?? defaults.swatches[i];
                Vector3 fill = Control.HexToRGB(swatch.fill);
                WorkOut(fill, dark, light, out Vector3 shade, out Vector3 ink, out Vector3 pocket);
                Put(new Vector4(fill, 1f));
                Put(new Vector4(HexOr(swatch.shade, shade), 1f));
                Put(new Vector4(HexOr(swatch.ink, ink), 1f));
                Put(new Vector4(HexOr(swatch.pocket, pocket), 1f));
            }

            Put(new Vector4(Control.HexToRGB(string.IsNullOrEmpty(palette.drained) ? defaults.drained : palette.drained), 1f));
            Put(new Vector4(Control.HexToRGB(string.IsNullOrEmpty(palette.drainedLine) ? defaults.drainedLine : palette.drainedLine), 1f));
            Put(new Vector4(Control.HexToRGB(string.IsNullOrEmpty(palette.lost) ? defaults.lost : palette.lost), 1f));
        }

        // The palette's own swatch of a name that names a fill; null when it leaves the swatch out.
        private static FolderSwatch? OwnSwatch(PaletteDefinition palette, string name)
        {
            List<FolderSwatch> own = palette.swatches;
            for (int i = 0; i < own.Count; i++)
                if (own[i].fill.Length > 0 && string.Equals(own[i].name, name, StringComparison.OrdinalIgnoreCase)) return own[i];

            return null;
        }

        private static bool AreSameSwatches(KindSet a, KindSet b)
        {
            if (a.swatches.Count != swatchCount || b.swatches.Count != swatchCount) return false;

            for (int i = 0; i < swatchCount; i++)
                if (!string.Equals(a.swatches[i].name, b.swatches[i].name, StringComparison.OrdinalIgnoreCase)) return false;

            return true;
        }

        private static Vector3 HexOr(string hex, Vector3 fallback) => string.IsNullOrEmpty(hex) ? fallback : Control.HexToRGB(hex);
        #endregion
    }
}
