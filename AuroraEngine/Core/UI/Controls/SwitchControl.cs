using ArctisAurora.Core.Animation;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using System.Numerics;

namespace ArctisAurora.Core.UI.Controls
{
    // A part of a switch: a row's pill, the thumb, or an option's caption.
    public readonly struct SwitchItem : IListItem
    {
        public readonly string text;
        public readonly PaletteRole colour;
        public readonly bool isPill;
        public readonly bool isThumb;

        private readonly (bool isPill, bool isThumb, int index) key;

        public object Key => key;

        private SwitchItem(string text, PaletteRole colour, bool isPill, bool isThumb, int index)
        {
            this.text = text;
            this.colour = colour;
            this.isPill = isPill;
            this.isThumb = isThumb;
            key = (isPill, isThumb, index);
        }

        internal static SwitchItem Pill(int row) => new SwitchItem("", PaletteRole.None, true, false, row);
        internal static SwitchItem Thumb() => new SwitchItem("", PaletteRole.None, false, true, 0);
        internal static SwitchItem Caption(int option, string text, bool isChosen) =>
            new SwitchItem(text, isChosen ? PaletteRole.Ink : PaletteRole.MutedInk, false, false, option);
    }

    // Several options in pills of one or more rows, with a thumb that slides behind the chosen one.
    [A_XSDType("Switch", "UI")]
    public sealed class SwitchControl : ContainerControl
    {
        private LayoutRect[] segments = Array.Empty<LayoutRect>();
        private string[] _options = Array.Empty<string>();

        public Action<int>? onChanged;

        public IReadOnlyList<string> options
        {
            get => _options;
            set
            {
                _options = value.ToArray();
                segments = new LayoutRect[_options.Length];
                selected = _selected;
            }
        }

        [A_XSDElementProperty("Options", "UI", "The options' captions, comma separated, in order.")]
        public string optionList
        {
            get => string.Join(",", _options);
            set => options = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        }

        [A_XSDElementProperty("Columns", "UI", "Most options on one row; 0 keeps them all on one row.")]
        public int columns
        {
            get => _columns;
            set
            {
                _columns = Math.Max(0, value);
                selected = _selected;
            }
        }
        private int _columns;

        [A_XSDElementProperty("Spacing", "UI", "Space between rows in pixels.")]
        public float Spacing
        {
            get => field;
            set
            {
                field = value;
                InvalidateLayout();
            }
        }

        [A_XSDElementProperty("Selected", "UI", "Index of the chosen option.")]
        public int selected
        {
            get => _selected;
            set
            {
                _selected = Math.Clamp(value, 0, Math.Max(0, _options.Length - 1));
                _from = _selected;
                ShowParts();
                Thumb.horizontalPosition = 1f;
                InvalidateArrange();
            }
        }
        private int _selected;
        private int _from;

        private int PerRow => _columns > 0 ? _columns : Math.Max(1, _options.Length);
        private int Rows => (_options.Length + PerRow - 1) / PerRow;

        public SwitchControl()
        {
            ControlParts.Build(this);
            selected = 0;
        }

        // Pills, then the thumb, then the captions, so the captions draw over the thumb.
        private void ShowParts()
        {
            int rows = Rows;
            string[] captions = _options;
            SwitchItem[] items = new SwitchItem[rows + 1 + captions.Length];
            for (int r = 0; r < rows; r++) items[r] = SwitchItem.Pill(r);
            items[rows] = SwitchItem.Thumb();
            for (int i = 0; i < captions.Length; i++) items[rows + 1 + i] = SwitchItem.Caption(i, captions[i], i == _selected);
            Fill<SwitchItem>(items);
        }

        private Control Pill(int row) => (Control)children[row];
        private Control Thumb => (Control)children[Rows];
        private Control Caption(int option) => (Control)children[Rows + 1 + option];

        #region ---- layout ----
        // A row's width at its captions' own sizes, without the thumb's inset.
        private float RowWidth(int row)
        {
            int perRow = PerRow;
            int last = Math.Min(_options.Length, (row + 1) * perRow);
            float width = 0f;
            for (int i = row * perRow; i < last; i++)
            {
                Control caption = Caption(i);
                width += caption.DesiredSize.X + caption.margin.totalHorizontal;
            }
            return width;
        }

        private float Widest(int rows)
        {
            float widest = 0f;
            for (int r = 0; r < rows; r++) widest = MathF.Max(widest, RowWidth(r));
            return widest;
        }

        private float BlockHeight(int rows, float pillHeight) => rows == 0 ? 0f : rows * pillHeight + (rows - 1) * Spacing;

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            int rows = Rows;
            string[] captions = _options;
            for (int i = 0; i < captions.Length; i++) Caption(i).Measure(availableSize);
            float pillWidth = Widest(rows) + Thumb.margin.totalHorizontal;
            float pillHeight = 0f;
            for (int r = 0; r < rows; r++) pillHeight = Pill(r).Measure(new Vector2(pillWidth, availableSize.Y)).Y;

            arrange.desired = new Vector2(
                preferredWidth > 0 ? preferredWidth : pillWidth + padding.totalHorizontal,
                preferredHeight > 0 ? preferredHeight : BlockHeight(rows, pillHeight) + padding.totalVertical);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            SetFlag(ArrangeFlags.ArrangeDirty, false);
            if (_options.Length == 0) return;

            int rows = Rows;
            int perRow = PerRow;
            Control thumb = Thumb;
            LayoutRect inner = finalRect.Shrink(padding);
            Thickness inset = thumb.margin;
            float pillHeight = Pill(0).DesiredSize.Y;
            float top = inner.y + (inner.height - BlockHeight(rows, pillHeight)) * 0.5f;
            float widest = Widest(rows);

            for (int r = 0; r < rows; r++)
            {
                float y = top + r * (pillHeight + Spacing);
                Pill(r).Arrange(new LayoutRect(inner.x, y, widest + inset.totalHorizontal, pillHeight));

                int first = r * perRow;
                int last = Math.Min(_options.Length, first + perRow);
                float share = (widest - RowWidth(r)) / (last - first);
                float x = inner.x + inset.left;
                for (int i = first; i < last; i++)
                {
                    Control caption = Caption(i);
                    Vector2 c = caption.DesiredSize;
                    float w = c.X + caption.margin.totalHorizontal + share;
                    segments[i] = new LayoutRect(x, y + inset.top, w, pillHeight - inset.totalVertical);
                    caption.Arrange(new LayoutRect(x + (w - c.X) * 0.5f, y + (pillHeight - c.Y) * 0.5f, c.X, c.Y));
                    x += w;
                }
            }

            LayoutRect a = segments[_from], b = segments[_selected];
            float t = thumb.horizontalPosition;
            LayoutRect rect = new LayoutRect(a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t,
                a.width + (b.width - a.width) * t, a.height + (b.height - a.height) * t);
            thumb.Measure(rect.size);
            thumb.Arrange(rect);
        }
        #endregion

        #region ---- pointer ----
        public override bool OnPointerPress(PointerEvent e)
        {
            base.OnPointerPress(e);
            return true;
        }

        public override bool OnPointerRelease(PointerEvent e)
        {
            if (e.button != PointerEvent.leftButton) return true;

            base.OnPointerRelease(e);
            string[] captions = _options;
            if (captions.Length == 0) return true;

            int picked = 0;
            float nearest = float.MaxValue;
            for (int i = 0; i < captions.Length; i++)
            {
                LayoutRect r = Caption(i).arrangedRect;
                float distance = Vector2.DistanceSquared(e.point, new Vector2(r.x + r.width * 0.5f, r.y + r.height * 0.5f));
                if (distance < nearest) { nearest = distance; picked = i; }
            }
            Pick(picked);
            return true;
        }

        protected internal override bool takesKeys => _options.Length > 0;

        // Goes on to the next option, round to the first.
        protected internal override void TakeByKey() => Pick((_selected + 1) % _options.Length);

        private void Pick(int picked)
        {
            if (picked == _selected) return;

            _from = _selected;
            _selected = picked;
            ShowParts();
            Thumb.horizontalPosition = 0f;
            Animations.Play(Thumb, "switch-slide", false);
            onChanged?.Invoke(picked);
        }
        #endregion
    }
}
