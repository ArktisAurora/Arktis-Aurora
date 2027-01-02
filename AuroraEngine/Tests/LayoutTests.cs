using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Registry.Assets;
using ArctisAurora.Core.Testing;
using ArctisAurora.Core.UI;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Registry;
using ArctisAurora.EngineWork.Rendering;
using System.Numerics;

namespace ArctisAurora.Tests
{
    internal static class LayoutTests
    {
        [A_XSDActionDependency("Layout.LeastWindowWidth", "Test")]
        private static IEnumerator<int> LeastWindowWidth(TestContext t)
        {
            RenderWindow window = Engine.OpenWindow("layout-least", 1100, 400, 100, 100);
            window.ui.uiRoot = new WindowRoot { minWidth = 1024f };
            yield return 5;
            t.Check(Narrowed(window) >= 1024, $"a window stays as wide as its tree needs: {Narrowed(window)}");
            window.ui.uiRoot = new WindowRoot();
            yield return 5;
            t.Check(Narrowed(window) < 1024, $"and one whose tree needs no width does not: {Narrowed(window)}");
            Engine.CloseWindow(window);
            yield return 3;
        }

        // How wide the window is after it was asked to be 600 px.
        private static unsafe int Narrowed(RenderWindow window)
        {
            AGlfwWindow._glfw.SetWindowSize(window.os.handle, 600, 400);
            AGlfwWindow._glfw.GetWindowSize(window.os.handle, out int width, out _);
            return width;
        }

        [A_XSDActionDependency("Layout.RequestedBounds", "Test")]
        private static IEnumerator<int> RequestedBounds(TestContext t)
        {
            RenderWindow window = Engine.OpenWindow("layout-bounds", 800, 400, 200, 100);
            WindowRoot root = new WindowRoot();
            window.ui.uiRoot = root;
            yield return 5;

            Vector2 pointer = window.mousePos;
            window.os.RequestBounds(150, 100, 850, 500);
            t.Check(root.arrangedRect.width == 850f && root.arrangedRect.height == 500f, $"the tree takes the new size at once: {root.arrangedRect.width}x{root.arrangedRect.height}");
            if (OperatingSystem.IsWindows())
                t.Check(Bounds(window) == (200, 100, 800, 400), $"the OS window waits for the end of the frame: {Bounds(window)}");
            yield return 5;
            t.Check(Bounds(window) == (150, 100, 850, 500), $"and then has the new bounds: {Bounds(window)}");
            if (OperatingSystem.IsWindows())
                t.Check(window.mousePos == pointer + new Vector2(50f, 0f), $"the pointer keeps its place on screen: {pointer} to {window.mousePos}");
            t.Check(window.swapchainExtent.Width == 850 && window.swapchainExtent.Height == 500, $"the swapchain matches: {window.swapchainExtent.Width}x{window.swapchainExtent.Height}");

            WindowFrameControl frame = new WindowFrameControl();
            root = new WindowRoot();
            root.AddChild(frame);
            window.ui.uiRoot = root;
            yield return 5;
            yield return t.Drag(frame, new Vector2(848f, 250f), new Vector2(948f, 250f));
            yield return 5;
            t.Check(Bounds(window) == (150, 100, 950, 500), $"a dragged edge ends where the pointer let go: {Bounds(window)}");
            t.Check(window.swapchainExtent.Width == 950, $"and the swapchain with it: {window.swapchainExtent.Width}");

            root = new WindowRoot { minWidth = 820f };
            window.ui.uiRoot = root;
            yield return 5;
            window.os.RequestBounds(150, 100, 600, 500);
            yield return 5;
            t.Check(Bounds(window).width >= 820 && root.arrangedRect.width == Bounds(window).width, $"a refused width lays out at the granted one: {root.arrangedRect.width} in {Bounds(window).width}");
            Engine.CloseWindow(window);
            yield return 3;
        }

        [A_XSDActionDependency("Layout.LongFrameDrag", "Test")]
        private static IEnumerator<int> LongFrameDrag(TestContext t)
        {
            RenderWindow window = Engine.OpenWindow("layout-long-drag", 600, 400, 100, 100);
            WindowFrameControl frame = new WindowFrameControl();
            WindowRoot root = new WindowRoot();
            root.AddChild(frame);
            window.ui.uiRoot = root;
            yield return 5;

            int ticks = t.Drag(frame, new Vector2(598f, 200f), new Vector2(1198f, 200f), 150);
            int moves = 0;
            int last = 600;
            for (int i = 0; i < ticks; i++)
            {
                yield return 1;
                int width = Bounds(window).width;
                if (width != last) moves++;
                last = width;
            }
            t.Check(moves >= 15, $"the edge follows the pointer all the way: {moves} moves in {ticks} ticks");
            yield return 5;
            t.Check(Bounds(window).width == 1200, $"and ends where it let go: {Bounds(window).width}");
            Engine.CloseWindow(window);
            yield return 3;
        }

        private static unsafe (int x, int y, int width, int height) Bounds(RenderWindow window)
        {
            AGlfwWindow._glfw.GetWindowPos(window.os.handle, out int x, out int y);
            AGlfwWindow._glfw.GetWindowSize(window.os.handle, out int width, out int height);
            return (x, y, width, height);
        }

        [A_XSDActionDependency("Layout.StackPanelArranges", "Test")]
        private static IEnumerator<int> StackPanelArranges(TestContext t)
        {
            StackPanelControl panel = new StackPanelControl
            {
                Spacing = 4f,
                horizontalAlignment = HorizontalAlignment.Left,
                verticalAlignment = VerticalAlignment.Top
            };
            float[] heights = { 20f, 30f, 40f };
            StackPanelControl[] children = new StackPanelControl[heights.Length];
            for (int i = 0; i < heights.Length; i++)
            {
                children[i] = new StackPanelControl { preferredWidth = 50f, preferredHeight = heights[i] };
                panel.AddChild(children[i]);
            }
            t.Show(panel);
            yield return 2;

            float top = panel.arrangedRect.y;
            t.Check(children[0].arrangedRect.y == top, "first child sits at the panel's top");
            t.Check(children[1].arrangedRect.y == top + 24f, "second child sits 20 + 4 below the first");
            t.Check(children[2].arrangedRect.y == top + 58f, "third child sits 30 + 4 below the second");
            for (int i = 0; i < heights.Length; i++)
                t.Check(children[i].arrangedRect.height == heights[i], $"child {i} keeps its {heights[i]} px height");
            t.Check(panel.DesiredSize.Y == 98f, "panel wants its children's heights plus two gaps");
        }

        [A_XSDActionDependency("Layout.WrapPanelWraps", "Test")]
        private static IEnumerator<int> WrapPanelWraps(TestContext t)
        {
            WrapPanelControl panel = new WrapPanelControl
            {
                Spacing = 4f,
                preferredWidth = 100f,
                horizontalAlignment = HorizontalAlignment.Left,
                verticalAlignment = VerticalAlignment.Top
            };
            StackPanelControl[] children = new StackPanelControl[3];
            for (int i = 0; i < children.Length; i++)
            {
                children[i] = new StackPanelControl { preferredWidth = 40f, preferredHeight = 20f };
                panel.AddChild(children[i]);
            }
            t.Show(panel);
            yield return 2;

            LayoutRect box = panel.arrangedRect;
            t.Check(children[0].arrangedRect.x == box.x && children[0].arrangedRect.y == box.y, "first child sits at the top left");
            t.Check(children[1].arrangedRect.x == box.x + 44f && children[1].arrangedRect.y == box.y, "second child fits beside the first, 40 + 4 along");
            t.Check(children[2].arrangedRect.x == box.x && children[2].arrangedRect.y == box.y + 24f, "third child does not fit in 100 px and starts a line 20 + 4 down");
            t.Check(panel.DesiredSize.Y == 44f, $"panel wants two lines plus a gap: {panel.DesiredSize.Y}");

            panel.ScaleBy(2f);
            yield return 2;
            box = panel.arrangedRect;
            t.Check(children[1].arrangedRect.x == box.x + 88f, $"scaled by 2, the gap between children doubles too, 80 + 8 along: {children[1].arrangedRect.x - box.x}");
            t.Check(children[2].arrangedRect.y == box.y + 48f, $"and so does the gap between lines, 40 + 8 down: {children[2].arrangedRect.y - box.y}");
        }

        [A_XSDActionDependency("Layout.StarChildCrossSize", "Test")]
        private static IEnumerator<int> StarChildCrossSize(TestContext t)
        {
            StackPanelControl bar = new StackPanelControl
            {
                orientation = StackPanelControl.Orientation.Horizontal,
                preferredHeight = 32f,
                horizontalAlignment = HorizontalAlignment.Stretch,
                verticalAlignment = VerticalAlignment.Top
            };
            bar.AddChild(new LabelControl { text = "Untitled", fontSize = 14, widthStar = 1f });
            bar.AddChild(new StackPanelControl { preferredWidth = 32f, preferredHeight = 32f });
            t.Show(bar);
            yield return 2;

            t.Check(bar.DesiredSize.Y == 32f, "an 8-character star label leaves a 32 px bar at 32 px");
            t.Check(bar.arrangedRect.height == 32f, "the bar is arranged 32 px tall");
        }

        [A_XSDActionDependency("Layout.GridAutoRowWrapsAtColumn", "Test")]
        private static IEnumerator<int> GridAutoRowWrapsAtColumn(TestContext t)
        {
            GridListControl grid = new GridListControl
            {
                horizontalAlignment = HorizontalAlignment.Left,
                verticalAlignment = VerticalAlignment.Top
            };
            grid.columnDefinitions.Add(new ColumnDefinition { sizeMode = GridSizeMode.Fixed, value = 100f });
            grid.columnDefinitions.Add(new ColumnDefinition { sizeMode = GridSizeMode.Fixed, value = 100f });
            grid.rowDefinitions.Add(new RowDefinition { sizeMode = GridSizeMode.Auto });

            TextRunControl wrapping = new TextRunControl
            {
                text = "The quick brown fox jumps over the lazy dog",
                gridRow = 0,
                gridColumn = 0
            };
            TextRunControl single = new TextRunControl { text = "x", gridRow = 0, gridColumn = 1 };
            grid.AddChild(wrapping);
            grid.AddChild(single);
            t.Show(grid);
            yield return 2;

            t.Check(wrapping.arrangedRect.width <= 100f, "the text is arranged inside its 100 px column");
            t.Check(wrapping.DesiredSize.Y > single.DesiredSize.Y * 1.5f, "the text wraps at its column's width");
            t.Check(grid.rowDefinitions[0].resolvedSize == wrapping.DesiredSize.Y, "the auto row is as tall as the wrapped text");
        }

        [A_XSDActionDependency("Layout.RotatedHitTest", "Test")]
        private static IEnumerator<int> RotatedHitTest(TestContext t)
        {
            StackPanelControl root = new StackPanelControl
            {
                horizontalAlignment = HorizontalAlignment.Stretch,
                verticalAlignment = VerticalAlignment.Stretch
            };
            StackPanelControl bar = new StackPanelControl
            {
                preferredWidth = 100f,
                preferredHeight = 20f,
                margin = new Thickness(60f),
                horizontalAlignment = HorizontalAlignment.Left,
                verticalAlignment = VerticalAlignment.Top
            };
            root.AddChild(bar);
            t.Show(root);
            yield return 2;

            LayoutRect r = bar.arrangedRect;
            Vector2 centre = new Vector2(r.x + r.width * 0.5f, r.y + r.height * 0.5f);
            t.Check(UIEngine.HitTest(root, centre + new Vector2(40f, 0f)) == bar, "upright, the bar is hit along its length");
            t.Check(UIEngine.HitTest(root, centre + new Vector2(0f, 40f)) != bar, "and missed below it");

            bar.rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * 0.5f);
            yield return 2;
            t.Check(UIEngine.HitTest(root, centre + new Vector2(0f, 40f)) == bar, "turned a quarter, it is hit where its end now pokes out");
            t.Check(UIEngine.HitTest(root, centre + new Vector2(40f, 0f)) != bar, "and missed where the upright bar was");
            t.Check(MathF.Abs(bar.arrange.subtreeBounds.height - 100f) < 0.01f, $"its bounds are the turned box: {bar.arrange.subtreeBounds.height}");
        }

        [A_XSDActionDependency("Layout.HiddenSubtreeChanges", "Test")]
        private static IEnumerator<int> HiddenSubtreeChanges(TestContext t)
        {
            StackPanelControl root = new StackPanelControl
            {
                horizontalAlignment = HorizontalAlignment.Stretch,
                verticalAlignment = VerticalAlignment.Stretch,
                padding = new Thickness(60f)
            };
            StackPanelControl section = new StackPanelControl();
            WrapPanelControl tiles = new WrapPanelControl();
            StackPanelControl turned = new StackPanelControl
            {
                preferredWidth = 100f,
                preferredHeight = 20f,
                rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * 0.5f)
            };
            tiles.AddChild(turned);
            tiles.AddChild(new StackPanelControl { preferredWidth = 40f, preferredHeight = 20f });
            section.AddChild(tiles);
            root.AddChild(section);
            t.Show(root);
            yield return 2;
            t.Check(tiles.arrange.subtreeBounds.height > tiles.arrangedRect.height, "a turned child pokes out of its panel's box");

            turned.Destroy();
            section.hidden = true;
            yield return 2;

            section.hidden = false;
            yield return 2;
            t.Check(tiles.arrange.subtreeBounds.height == tiles.arrangedRect.height,
                $"shown again, the panel's bounds lose the child that went while it was hidden: {tiles.arrange.subtreeBounds.height} of {tiles.arrangedRect.height}");
        }

        [A_XSDActionDependency("Layout.ExpanderOpensToContentHeight", "Test")]
        private static IEnumerator<int> ExpanderOpensToContentHeight(TestContext t)
        {
            LabelControl content = new LabelControl { text = "Inside", fontSize = 16 };
            ExpanderControl expander = new ExpanderControl
            {
                preferredWidth = 300f,
                horizontalAlignment = HorizontalAlignment.Left,
                verticalAlignment = VerticalAlignment.Top
            };
            expander.AddChild(content);
            t.Show(expander);
            yield return 2;

            Control viewport = (Control)content.parent;
            float closed = expander.arrangedRect.height;
            t.Check(viewport.hidden, "closed, the content is hidden");

            expander.Toggle();
            yield return 30;
            t.Check(!viewport.hidden, "open, the content is shown");
            t.Check(content.arrangedRect.height > 0f && MathF.Abs(content.arrangedRect.height - content.DesiredSize.Y) < 0.01f,
                $"open, the content is arranged at its own height: {content.arrangedRect.height} of {content.DesiredSize.Y}");
            t.Check(MathF.Abs(expander.arrangedRect.height - (closed + content.DesiredSize.Y)) < 0.01f,
                $"open, the expander grows by the content's height: {expander.arrangedRect.height}");

            expander.Toggle();
            yield return 30;
            t.Check(viewport.hidden, "closed again, the content is hidden");
            t.Check(MathF.Abs(expander.arrangedRect.height - closed) < 0.01f, $"closed again, the expander is back to {closed}: {expander.arrangedRect.height}");
        }

        [A_XSDActionDependency("Layout.RewrapMatchesFresh", "Test")]
        private static IEnumerator<int> RewrapMatchesFresh(TestContext t)
        {
            IGlyphMetrics metrics = new FontAssetGlyphMetrics();
            AtlasMetaData atlas = AssetRegistries.GetRegistryByValueType<string, FontAsset>(typeof(FontAsset))["default"].atlasMetaData;
            string first = "Lorem ipsum\tdolor sit amet, consectetur adipiscing elit, sed do ￼ eiusmod "
                + "Pneumonoultramicroscopicsilicovolcanoconiosis tempor\tincididunt ut labore et dolore magna aliqua.";
            string second = first.Replace('o', 'W').Replace('e', 'M');

            BlockLayout? reused = null;
            foreach (string text in new[] { first, second })
            {
                List<TextMeasurer.Run> runs = Runs(text, atlas);
                foreach (float width in new[] { 400f, 150f, 400f })
                {
                    reused = TextMeasurer.MeasureBlock(runs, width, metrics, 1.5f, reuse: reused);
                    BlockLayout fresh = TextMeasurer.MeasureBlock(runs, width, metrics, 1.5f);
                    t.Check(Same(reused, fresh), $"{(text == first ? "first" : "second")} text at {width} px: a reused measure equals a fresh one");
                    t.Check(reused.lines.Count > 2, $"at {width} px the text wraps: {reused.lines.Count} lines");

                    reused = TextMeasurer.MeasureBlock(runs, width, metrics, 1.5f, 0f, new BandSlots(width), reused);
                    fresh = TextMeasurer.MeasureBlock(runs, width, metrics, 1.5f, 0f, new BandSlots(width));
                    t.Check(Same(reused, fresh), $"{(text == first ? "first" : "second")} text at {width} px around a float: a reused measure equals a fresh one");
                }
            }
            yield break;
        }

        // Edits a text at random places; every reused measure equals a fresh one, and the lines past an edit are kept.
        [A_XSDActionDependency("Layout.EditMatchesFresh", "Test")]
        private static IEnumerator<int> EditMatchesFresh(TestContext t)
        {
            const int edits = 1500;
            IGlyphMetrics metrics = new FontAssetGlyphMetrics();
            AtlasMetaData atlas = AssetRegistries.GetRegistryByValueType<string, FontAsset>(typeof(FontAsset))["default"].atlasMetaData;
            string[] pieces = { "a", " ", "\t", "\u00AD", "\u00A0", "word ", "AV To ", "  ", "Pneumonoultramicroscopicsilicovolcanoconiosis", "two words and more " };
            string opening = "";
            for (int i = 0; i < 12; i++) opening += "Lorem ipsum dolor sit amet, con\u00ADsectetur adipiscing\telit, sed do eiusmod tempor. ";

            Random random = new Random(7);
            foreach ((float width, float indent, bool styled) in new[] { (300f, 0f, false), (300f, 24f, false), (90f, 0f, true), (420f, 24f, true), (float.MaxValue, 0f, false) })
            {
                string text = opening;
                int bold = 100, italic = 260;
                BlockLayout reused = TextMeasurer.MeasureBlock(EditedRuns(text, bold, italic, styled, atlas), width, metrics, 1.5f, indent);
                int wrong = 0, kept = 0;
                for (int i = 0; i < edits; i++)
                {
                    int at = random.Next(text.Length + 1);
                    int removed = random.Next(3) == 0 ? Math.Min(random.Next(1, 20), text.Length - at) : 0;
                    string added = removed > 0 && random.Next(2) == 0 ? "" : pieces[random.Next(pieces.Length)];
                    if (text.Length - removed + added.Length < 300) continue;

                    int shift = added.Length - removed;
                    if (at + removed <= bold) bold += shift;
                    if (at + removed <= italic) italic += shift;
                    if (bold < 1 || italic <= bold) (bold, italic) = (100, 260);
                    text = string.Concat(text.AsSpan(0, at), added, text.AsSpan(at + removed));
                    if (italic >= text.Length) (bold, italic) = (100, 260);

                    // what pagination and alignment leave on the lines
                    foreach (TextLine line in reused.lines) (line.top, line.left) = (line.top + 7f, 3f);
                    TextLine last = reused.lines[^1];

                    List<TextMeasurer.Run> runs = EditedRuns(text, bold, italic, styled, atlas);
                    reused = TextMeasurer.MeasureBlock(runs, width, metrics, 1.5f, indent, reuse: reused);
                    if (!Same(reused, TextMeasurer.MeasureBlock(runs, width, metrics, 1.5f, indent))) wrong++;
                    if (ReferenceEquals(reused.lines[^1], last)) kept++;
                }
                t.Check(wrong == 0, $"at {width} px, indent {indent}, {(styled ? "three styles" : "one style")}: {wrong} of {edits} edits measure unlike a fresh one");
                t.Check(width == float.MaxValue || kept > edits / 3, $"and {kept} keep the last line");
            }
            yield break;
        }

        // one style, or regular, bold 20 and italic
        private static List<TextMeasurer.Run> EditedRuns(string text, int bold, int italic, bool styled, AtlasMetaData atlas)
        {
            if (!styled) return new List<TextMeasurer.Run> { new TextMeasurer.Run(text, 0, text.Length, "default", atlas, 16, FontStyle.Regular) };
            return new List<TextMeasurer.Run>
            {
                new TextMeasurer.Run(text, 0, bold, "default", atlas, 16, FontStyle.Regular),
                new TextMeasurer.Run(text, bold, italic - bold, "default", atlas, 20, FontStyle.Bold),
                new TextMeasurer.Run(text, italic, text.Length - italic, "default", atlas, 16, FontStyle.Italic),
            };
        }

        [A_XSDActionDependency("Layout.LabelShortens", "Test")]
        private static IEnumerator<int> LabelShortens(TestContext t)
        {
            const string whole = "Lorem ipsum dolor sit amet, consectetur adipiscing elit, sed do eiusmod tempor incididunt ut labore";
            LabelControl label = new LabelControl { text = whole, fontSize = 10f, lineHeight = 1.5f, maxLines = 2, preferredWidth = 120f };
            StackPanelControl panel = new StackPanelControl();
            panel.AddChild(label);
            t.Show(panel);
            yield return 2;
            t.Check(label.DesiredSize.Y == 30f && label.DesiredSize.X <= 120f, $"a long label stops at its two lines: {label.DesiredSize}");
            t.Check(label.text == whole, "and keeps its whole text");

            label.text = "Lorem";
            yield return 2;
            t.Check(label.DesiredSize.Y == 15f, $"given a short text, it takes one line: {label.DesiredSize}");

            label.text = whole;
            label.preferredWidth = 1000f;
            yield return 2;
            t.Check(label.DesiredSize.Y == 15f, $"given room, the long text stands whole on one line: {label.DesiredSize}");
        }

        [A_XSDActionDependency("Layout.TextBoxHint", "Test")]
        private static IEnumerator<int> TextBoxHint(TestContext t)
        {
            TextBoxControl box = new TextBoxControl { hint = "Search", preferredWidth = 200f, preferredHeight = 30f };
            StackPanelControl panel = new StackPanelControl();
            panel.AddChild(box);
            t.Show(panel);
            yield return 2;

            TextRunControl? hint = null;
            for (int i = 0; i < box.children.Count; i++)
                if (box.children[i] is TextRunControl { text: "Search" } run) hint = run;
            t.Check(hint is { alpha: 1f, role: PaletteRole.MutedInk } && box.text == "", "an empty box shows its hint, which is no text of its own");
            if (hint == null) yield break;

            yield return t.Click(box);
            yield return 2;
            t.Check(hint.alpha == 1f, "the caret alone leaves it");
            box.text = "a";
            yield return 2;
            t.Check(hint.alpha == 0f && box.text == "a", "the first character takes it away");
            box.text = "";
            yield return 2;
            t.Check(hint.alpha == 1f && box.text == "", "and an emptied box shows it again");
        }

        // regular, bold 20, italic, a formula, regular
        private static List<TextMeasurer.Run> Runs(string text, AtlasMetaData atlas)
        {
            int math = text.IndexOf('￼');
            return new List<TextMeasurer.Run>
            {
                new TextMeasurer.Run(text, 0, 12, "default", atlas, 16, FontStyle.Regular),
                new TextMeasurer.Run(text, 12, 18, "default", atlas, 20, FontStyle.Bold),
                new TextMeasurer.Run(text, 30, math - 30, "default", atlas, 16, FontStyle.Italic),
                new TextMeasurer.Run(text, math, 1, "default", atlas, 16, FontStyle.Regular, math: true, imageWidth: 30f, imageHeight: 14f, depth: 4f),
                new TextMeasurer.Run(text, math + 1, text.Length - math - 1, "default", atlas, 16, FontStyle.Regular),
            };
        }

        // the first 40 px start 60 px in
        private sealed class BandSlots : ILineSlots
        {
            private readonly float width;

            public BandSlots(float width) => this.width = width;

            public float Place(float y, float height, out float left, out float right)
            {
                left = y < 40f ? 60f : 0f;
                right = width;
                return y;
            }
        }

        private static bool Same(BlockLayout a, BlockLayout b)
        {
            if (a.width != b.width || a.height != b.height || a.lines.Count != b.lines.Count) return false;
            for (int i = 0; i < a.lines.Count; i++)
            {
                TextLine x = a.lines[i], y = b.lines[i];
                if (x.width != y.width || x.ascent != y.ascent || x.descent != y.descent || x.top != y.top
                    || x.left != y.left || x.room != y.room || x.hyphen != y.hyphen || x.segments.Count != y.segments.Count) return false;
                for (int s = 0; s < x.segments.Count; s++)
                    if (!x.segments[s].Equals(y.segments[s])) return false;
            }
            return true;
        }
    }
}
