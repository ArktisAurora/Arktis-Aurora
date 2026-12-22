using ArctisAurora.Core.Registry;

namespace ArctisAurora.Core.UI.Text
{
    // A label that wraps at the width it is measured to.
    [A_XSDType("WrappingLabel", "UI")]
    public sealed class WrappingLabel : LabelControl
    {
        protected override bool Wraps => true;
    }
}
