using ArctisAurora.Core.Data;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Registry.Assets;
using ArctisAurora.Core.UI.Text;
using System.Numerics;

namespace ArctisAurora.Core.UI.Controls
{
    // One recorded page on white paper, as large as the control holds.
    [A_XSDType("PagePreview", "UI")]
    public sealed class PagePreviewControl : Control
    {
        private RecordedPage? page;
        private bool isGrey;

        // Turns the pages: -1 back, 1 on.
        public Action<int>? onTurn;

        // Draws a page, in black and white for isGrey; null draws nothing.
        public void Show(RecordedPage? page, bool isGrey)
        {
            this.page = page;
            this.isGrey = isGrey;
            InvalidateArrange();
        }

        public override bool OnPointerScroll(PointerEvent e)
        {
            if (e.delta.Y != 0f) onTurn?.Invoke(e.delta.Y > 0f ? -1 : 1);
            return true;
        }

        // Where the paper is, and the layout pixels one of the page's takes.
        private LayoutRect Paper(in RecordedPage shown, out float scale)
        {
            LayoutRect room = arrange.arranged;
            scale = MathF.Min(room.width / shown.rect.width, room.height / shown.rect.height);
            float width = shown.rect.width * scale;
            float height = shown.rect.height * scale;
            return new LayoutRect(room.x + (room.width - width) * 0.5f, room.y + (room.height - height) * 0.5f, width, height);
        }

        internal override void Emit(float z)
        {
            if (page is not RecordedPage shown || !arrange.arranged.Overlaps(arrange.clip)) return;

            LayoutRect paper = Paper(in shown, out float scale);
            if (scale <= 0f) return;

            DataPool quads = UIEngine.Quads;
            LayoutRect view = arrange.clip;
            Vector4 whole = new Vector4(MathF.Max(paper.x, view.x), MathF.Max(paper.y, view.y), MathF.Min(paper.Right, view.Right), MathF.Min(paper.Bottom, view.Bottom));
            Vector4 ground = new Vector4(paper.x, paper.y, paper.Right, paper.Bottom);
            TextRunControl.WriteRect(quads, paper.x, paper.y, paper.width, paper.height, Palettes.Inline(Vector3.One), 1f, z, whole, ground);

            Vector2 from = new Vector2(shown.rect.x, shown.rect.y);
            Vector2 to = new Vector2(paper.x, paper.y);
            float hairline = 1f / UIEngine.pixelScale;
            for (int i = 0; i < shown.items.Count; i++)
            {
                DrawItem item = shown.items[i];
                Vector4 clip = new Vector4(
                    MathF.Max(whole.X, (item.clip.X - from.X) * scale + to.X), MathF.Max(whole.Y, (item.clip.Y - from.Y) * scale + to.Y),
                    MathF.Min(whole.Z, (item.clip.Z - from.X) * scale + to.X), MathF.Min(whole.W, (item.clip.W - from.Y) * scale + to.Y));
                if (clip.X >= clip.Z || clip.Y >= clip.W) continue;

                Vector2 at = (new Vector2(item.x, item.y) - from) * scale + to;
                LayoutRect box = new LayoutRect(at.X, at.Y, item.width * scale, item.height * scale);
                uint paint = Palettes.Inline(isGrey ? PrintJob.Grey(item.color) : item.color);
                switch (item.kind)
                {
                    case DrawKind.Glyph:
                        TextRunControl.WriteGlyph(quads, item.character, item.face, paint, item.alpha, item.font!, item.size * scale, 0u, 0f, at.X, at.Y, z, clip, ground);
                        break;
                    case DrawKind.Rect:
                        // what shows of it on whole pixels, a line never thinner than one
                        float left = UIScaling.Snap(this, MathF.Max(box.x, clip.X));
                        float top = UIScaling.Snap(this, MathF.Max(box.y, clip.Y));
                        float right = UIScaling.Snap(this, MathF.Min(box.Right, clip.Z));
                        float bottom = UIScaling.Snap(this, MathF.Min(box.Bottom, clip.W));
                        TextRunControl.WriteRect(quads, left, top, MathF.Max(hairline, right - left), MathF.Max(hairline, bottom - top), paint, item.alpha, z, whole, ground);
                        break;
                    case DrawKind.Image:
                        TextRunControl.WriteImage(quads, TextureAsset.ForFile(item.source!), item.source!, box, new Vector2(box.width, box.height), item.rotation, item.alpha, z, clip);
                        break;
                    case DrawKind.Icon:
                        if (Outline.OfIcon(item.source) != null) IconControl.Write(quads, item.source!, box, paint, item.alpha, z, clip);
                        break;
                }
            }
        }
    }
}
