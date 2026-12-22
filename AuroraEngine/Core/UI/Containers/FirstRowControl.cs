using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers
{
    // A wrap panel as tall as its first line: the children past that line's end are cut off.
    [A_XSDType("FirstRow", "UI")]
    public sealed class FirstRowControl : WrapPanelControl
    {
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            Vector2 size = base.MeasureCore(availableSize);
            float right = 0f;
            float height = 0f;
            List<Entity> tiles = children;
            for (int i = 0; i < tiles.Count; i++)
            {
                if (tiles[i] is not Control { hidden: false } child) continue;

                Vector2 box = child.DesiredSize;
                if (right > 0f && right + Spacing + box.X > availableSize.X) break;
                right += right > 0f ? Spacing + box.X : box.X;
                height = MathF.Max(height, box.Y);
            }
            arrange.desired = new Vector2(size.X, height);
            return arrange.desired;
        }
    }
}
