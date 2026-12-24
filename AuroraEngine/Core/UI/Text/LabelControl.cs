using ArctisAurora.Core.Animation;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Document;
using System.Numerics;

namespace ArctisAurora.Core.UI.Text
{
    // Text that is drawn and never edited — a button's caption, a row in a list.
    [A_XSDType("Label", "UI")]
    public class LabelControl : TextRunControl
    {
        [A_XSDElementProperty("MaxLines", "UI", "Lines the text wraps to before an ellipsis cuts it short. 0 keeps it on one line at its own width.")]
        public int maxLines
        {
            get => field;
            set
            {
                if (field == value) return;
                field = value;
                InvalidateLayout();
            }
        }

        [A_XSDElementProperty("TextAlign", "UI", "Where each line of a label with MaxLines sits across its width.")]
        public TextAlignment textAlign
        {
            get => field;
            set
            {
                if (field == value) return;
                field = value;
                InvalidateLayout();
            }
        }

        [A_XSDElementProperty("Strikethrough", "UI", "How much of the text a line runs through, from 0 to 1.")]
        [A_Animatable(typeof(ArrangeData), nameof(ArrangeData.reveal), LayoutChange.Arrange)]
        public float strikethrough
        {
            get => arrange.reveal;
            set
            {
                if (arrange.reveal == value) return;
                arrange.reveal = value;
                InvalidateArrange();
            }
        }

        protected override float Struck => strikethrough;

        protected override bool Wraps => maxLines > 0;

        protected override TextAlignment Alignment => textAlign;

        public override Control? ActiveContextTarget() => (parent as Control)?.ActiveContextTarget();

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            Lengthen();
            Vector2 size = base.MeasureCore(availableSize);
            return maxLines > 0 && Shorten(maxLines) ? base.MeasureCore(availableSize) : size;
        }
    }
}
