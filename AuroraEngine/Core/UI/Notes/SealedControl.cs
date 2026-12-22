using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;

namespace ArctisAurora.Core.UI.Notes
{
    // A locked sealed run in a note: one [ENCRYPTED] button that asks for its password.
    [A_XSDType("Sealed", "UI")]
    public sealed class SealedControl : ButtonControl
    {
        public readonly NoteSealed note;

        public SealedControl(NoteSealed note)
        {
            this.note = note;
            ControlParts.Build(this);
            RegisterOnRelease(_ =>
            {
                for (Control? c = parent as Control; c != null; c = c.parent as Control)
                    if (c is DocumentEditorControl editor)
                    {
                        editor.UnlockSeal(note, null);
                        break;
                    }
                return true;
            });
        }
    }
}
