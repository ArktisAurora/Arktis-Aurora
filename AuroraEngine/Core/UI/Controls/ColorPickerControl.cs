using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Text;
using System.Globalization;
using System.Numerics;

namespace ArctisAurora.Core.UI.Controls
{
    // A colour chosen from a saturation/brightness field and a hue strip, or typed as hex.
    [A_XSDType("ColorPicker", "UI")]
    public sealed class ColorPickerControl : PanelControl
    {
        // a drag released or a hex committed
        public Action<string>? onPicked;

        // the two fields a colour is picked in, and what marks the pick in each
        private readonly Control shades;
        private readonly Control shadeHandle;
        private readonly Control hues;
        private readonly Control hueHandle;

        // what shows the colour
        private readonly Control shadesHue;
        private readonly Control swatch;
        private readonly TextBoxControl hexBox;

        // the colour in HSV, so the handles keep their place through greys
        private float hue;
        private float saturation;
        private float brightness;

        // the field being dragged in
        private Control? dragging;

        [A_XSDElementProperty("Hex", "UI", "The colour shown, as #RRGGBB.")]
        public string hex
        {
            get => ToHex(HsvToRgb(hue, saturation, brightness));
            set
            {
                if (!TryParseHex(value, out Vector3 rgb)) return;

                (float h, float s, float v) = RgbToHsv(rgb);
                if (s > 0f) hue = h;
                saturation = s;
                brightness = v;
                Sync();
            }
        }

        public ColorPickerControl()
        {
            ControlParts.Build(this);
            shades = FindByName("ColorPicker.Shades");
            shadesHue = FindByName("ColorPicker.Hue");
            shadeHandle = FindByName("ColorPicker.ShadeHandle");
            hues = FindByName("ColorPicker.Hues");
            hueHandle = FindByName("ColorPicker.HueHandle");
            swatch = FindByName("ColorPicker.Swatch");
            hexBox = (TextBoxControl)FindByName("ColorPicker.Hex");
            hexBox.onCommit = CommitHex;
            hexBox.onCancel = Sync;

            hex = "#FFFFFF";
        }

        #region ---- pointer ----
        public override bool OnPointerPress(PointerEvent e)
        {
            if (e.button != PointerEvent.leftButton) return false;

            dragging = shades.arrangedRect.Contains(e.point) ? shades
                     : hues.arrangedRect.Contains(e.point) ? hues
                     : null;
            if (dragging == null) return false;

            Sync();
            PickAt(e.point);
            StartDrag();
            return true;
        }

        public override void OnDrag(PointerEvent e)
        {
            base.OnDrag(e);
            PickAt(e.point);
        }

        public override void OnDragStop(bool accepted)
        {
            base.OnDragStop(accepted);
            if (dragging == null) return;

            dragging = null;
            onPicked?.Invoke(hex);
        }

        private void PickAt(Vector2 point)
        {
            (float h, float s, float v) = (hue, saturation, brightness);
            if (dragging != null)
            {
                LayoutRect rect = dragging.arrangedRect;
                float down = Math.Clamp((point.Y - rect.y) / rect.height, 0f, 1f);
                if (dragging == shades)
                {
                    saturation = Math.Clamp((point.X - rect.x) / rect.width, 0f, 1f);
                    brightness = 1f - down;
                }
                else hue = down * 360f % 360f;
            }

            if (hue != h || saturation != s || brightness != v) Sync();
        }

        private void CommitHex(string value)
        {
            if (!TryParseHex(value, out _))
            {
                Sync();
                return;
            }

            hex = value;
            onPicked?.Invoke(hex);
        }
        #endregion

        // Paints and places the parts from the HSV state.
        private void Sync()
        {
            string shown = hex;
            shadesHue.colorHex = ToHex(HsvToRgb(hue, 1f, 1f));
            shadeHandle.colorHex = shown;
            shadeHandle.horizontalPosition = saturation;
            shadeHandle.verticalPosition = 1f - brightness;
            hueHandle.colorHex = shadesHue.colorHex;
            hueHandle.verticalPosition = hue / 360f;
            swatch.colorHex = shown;
            if (!hexBox.isEditing) hexBox.text = shown;
        }

        #region ---- colour ----
        // #RRGGBB, or #RRGGBBAA with the alpha dropped; the hash is optional.
        public static bool TryParseHex(string? value, out Vector3 rgb)
        {
            rgb = Vector3.Zero;
            if (value == null) return false;

            string digits = value.Trim().TrimStart('#');
            if (digits.Length == 8) digits = digits[..6];
            if (digits.Length != 6 || !int.TryParse(digits, NumberStyles.HexNumber, null, out int packed)) return false;

            rgb = new Vector3((packed >> 16 & 0xFF) / 255f, (packed >> 8 & 0xFF) / 255f, (packed & 0xFF) / 255f);
            return true;
        }

        public static string ToHex(Vector3 rgb) =>
            $"#{(int)MathF.Round(rgb.X * 255f):X2}{(int)MathF.Round(rgb.Y * 255f):X2}{(int)MathF.Round(rgb.Z * 255f):X2}";

        public static Vector3 HsvToRgb(float h, float s, float v)
        {
            float c = v * s;
            float x = c * (1f - MathF.Abs(h / 60f % 2f - 1f));
            float m = v - c;

            (float r, float g, float b) = (h % 360f) switch
            {
                < 60f => (c, x, 0f),
                < 120f => (x, c, 0f),
                < 180f => (0f, c, x),
                < 240f => (0f, x, c),
                < 300f => (x, 0f, c),
                _ => (c, 0f, x)
            };
            return new Vector3(r + m, g + m, b + m);
        }

        public static (float h, float s, float v) RgbToHsv(Vector3 rgb)
        {
            float max = MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z));
            float min = MathF.Min(rgb.X, MathF.Min(rgb.Y, rgb.Z));
            float d = max - min;

            float h = d == 0f ? 0f
                    : max == rgb.X ? 60f * ((rgb.Y - rgb.Z) / d % 6f)
                    : max == rgb.Y ? 60f * ((rgb.Z - rgb.X) / d + 2f)
                    : 60f * ((rgb.X - rgb.Y) / d + 4f);
            if (h < 0f) h += 360f;

            return (h, max == 0f ? 0f : d / max, max);
        }
        #endregion
    }
}
