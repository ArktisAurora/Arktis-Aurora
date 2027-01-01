using ArctisAurora.Core.Registry;

namespace ArctisAurora.EngineWork
{
    // One remembered rebind. Modifiers are a single space-separated string rather than child
    // elements, because the settings diff compares list entries by their scalars alone.
    [A_XSDType("Bind", "Settings")]
    public class KeybindOverride
    {
        [A_XSDElementProperty("Action", "Settings", "Name of the action whose bind moved.")]
        public string action { get; set; } = "";

        [A_XSDElementProperty("Default", "Settings", "Space-separated keys the bind shipped with, its trigger last.")]
        public string shipped { get; set; } = "";

        [A_XSDElementProperty("Trigger", "Settings", "Key the action now fires on.")]
        public Keys trigger { get; set; }

        [A_XSDElementProperty("Modifiers", "Settings", "Space-separated keys that must be held with the trigger.")]
        public string modifiers { get; set; } = "";
    }

    [A_XSDType("InputBindings", "Settings", AllowedChildren = typeof(KeybindOverride))]
    public class InputBindings : ISettingsGroup
    {
        [A_XSDElementProperty("Bind", "Settings")]
        public List<KeybindOverride> binds = new List<KeybindOverride>();

        private static readonly Core.Diagnostics.LogChannel Log = Core.Diagnostics.LogChannel.For("Input");

        // Keeps where a bind is now: one entry per bind, none for one back on the combo it shipped with.
        public void Remember(KeybindDefinition bind)
        {
            KeybindOverride? entry = null;
            for (int i = 0; i < binds.Count && entry == null; i++)
                if (binds[i].shipped == bind.shipped && string.Equals(binds[i].action, bind.actionName, StringComparison.OrdinalIgnoreCase))
                    entry = binds[i];

            if (!bind.isMoved)
            {
                if (entry != null) binds.Remove(entry);
                return;
            }

            if (entry == null)
            {
                entry = new KeybindOverride { action = bind.actionName, shipped = bind.shipped };
                binds.Add(entry);
            }

            entry.trigger = bind.trigger;
            entry.modifiers = "";
            for (int i = 0; i < bind.modifiers.Count; i++)
                entry.modifiers += (i == 0 ? "" : " ") + bind.modifiers[i].key;
        }

        // Moves every remembered bind the map still has.
        public void ApplyTo(GestureMatcher matcher)
        {
            foreach (KeybindOverride entry in binds)
            {
                if (matcher.Find(entry.action, entry.shipped) is KeybindDefinition bind)
                    matcher.Rebind(bind, entry.trigger, ParseModifiers(entry.modifiers));
                else
                    Log.Warn($"no bind for '{entry.action}' shipped on '{entry.shipped}' — not rebinding.");
            }
        }

        public static List<KeybindModifier> ParseModifiers(string modifiers) =>
            modifiers.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(k => new KeybindModifier { key = Enum.Parse<Keys>(k) })
                .ToList();
    }
}
