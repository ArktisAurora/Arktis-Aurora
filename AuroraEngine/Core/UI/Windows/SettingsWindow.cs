using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Registry;
using ArctisAurora.EngineWork.Rendering;
using Silk.NET.Vulkan;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ArctisAurora.Core.UI.Windows
{
    // One category button of the settings screen.
    public readonly struct SettingsCategory : IListItem
    {
        public readonly string name;
        public readonly bool isShown;
        public readonly bool isUltra;

        public object Key => name;
        public bool isUltraShown => isUltra && isShown;

        public SettingsCategory(string name, bool isShown, bool isUltra)
        {
            this.name = name;
            this.isShown = isShown;
            this.isUltra = isUltra;
        }
    }

    // Which editor a settings row shows.
    public enum SettingEditor : byte
    {
        Text, Check, Switch, Pick, Choice, Keys, Locked, Claim, Claimed, SignIn, SigningIn, SignedIn, Toggle
    }

    // One row of the settings screen: a setting's value, a keybind, a file type or an account.
    public readonly struct SettingRow : IListItem
    {
        private readonly string category;
        private readonly int index;
        public readonly SettingEditor editor;

        // what the row shows
        public readonly string caption;
        public readonly string text;
        public readonly string options;
        public readonly string[]? choices;
        public readonly int selected;
        public readonly bool isChecked;
        public readonly bool isUltra;

        // what its editor changes
        public readonly Setting? setting;
        public readonly MemberInfo? member;
        public readonly KeybindDefinition? bind;
        public readonly Action? claim;

        public object Key => (category, index);
        public bool isCheck => editor == SettingEditor.Check;
        public bool isSwitch => editor == SettingEditor.Switch;
        public bool isPick => editor == SettingEditor.Pick;
        public bool isChoice => editor == SettingEditor.Choice;
        public bool isKeys => editor == SettingEditor.Keys;
        public bool isMovedKeys => editor == SettingEditor.Keys && bind!.isMoved;
        public bool isLocked => editor == SettingEditor.Locked;
        public bool isClaim => editor == SettingEditor.Claim;
        public bool isClaimed => editor == SettingEditor.Claimed;
        public bool isSignIn => editor == SettingEditor.SignIn;
        public bool isSigningIn => editor == SettingEditor.SigningIn;
        public bool isSignedIn => editor == SettingEditor.SignedIn;
        public bool isToggle => editor == SettingEditor.Toggle;
        public bool isUltraCheck => isUltra && isCheck;
        public bool isUltraSwitch => isUltra && isSwitch;
        public bool isUltraPick => isUltra && isPick;
        public bool isUltraText => isUltra && editor == SettingEditor.Text;

        public SettingRow(string category, int index, SettingEditor editor, string caption, string text = "", string options = "", int selected = 0,
            bool isChecked = false, Setting? setting = null, MemberInfo? member = null, KeybindDefinition? bind = null, Action? claim = null, string[]? choices = null,
            bool isUltra = false)
        {
            this.category = category;
            this.index = index;
            this.editor = editor;
            this.caption = caption;
            this.text = text;
            this.options = options;
            this.selected = selected;
            this.isChecked = isChecked;
            this.setting = setting;
            this.member = member;
            this.bind = bind;
            this.claim = claim;
            this.choices = choices;
            this.isUltra = isUltra;
        }
    }

    // Every settings group the registry knows, plus the active keybinds, as one screen. The shell is
    // Settings.ui.axml — frame, title bar and star sizing come from there; only the rows are reflected,
    // because a new setting has to appear without anyone authoring it. Built per open and closed by
    // its own title bar, the same as a torn-off tab window.
    public static class SettingsWindow
    {
        private static readonly Diagnostics.LogChannel Log = Diagnostics.LogChannel.For("Settings");

        private const string windowName = "settings";
        private const string document = "settings";
        internal const string keybindsCategory = "Keybinds";
        internal const string fileTypesCategory = "File types";
        public const string accountsCategory = "Accounts";

        // Adds the app's account rows; the category shows only when it is set.
        public static Action<List<SettingRow>>? collectAccounts;

        private static StackPanelControl? _categories;
        private static LabelControl? _heading;
        private static StackPanelControl? _rows;
        private static string _category = "";
        private static Control? _apply;
        private static Control? _applyShut;
        private static bool _keybindsMoved;

        // the categories, the rows of the one shown, and a bind's modifier keys
        private static readonly List<SettingsCategory> named = new List<SettingsCategory>(16);
        private static readonly List<SettingRow> shown = new List<SettingRow>(64);
        private static readonly List<Keys> modifierKeys = new List<Keys>(4);

        public static unsafe void Open(RenderWindow source)
        {
            if (source == null) return;

            // One screen at a time; a second ask raises the one already up.
            if (Engine.windows.TryGetValue(windowName, out RenderWindow existing) && !existing.closeRequested)
            {
                existing.os.Show();
                existing.os.Focus();
                return;
            }

            Diagnostics.Profiling.Zone.Start("Settings.Parse");
            WindowRoot root = (WindowRoot)Control.ParseXML(document);
            Diagnostics.Profiling.Zone.End("Settings.Parse");

            Diagnostics.Profiling.Zone.Start("Settings.CreateWindow");
            uint width = UIScaling.ToPixels(source, (uint)root.preferredWidth);
            uint height = UIScaling.ToPixels(source, (uint)root.preferredHeight);
            RenderWindow window = Engine.OpenMenuWindow(windowName, width, height, true);
            window.ui.uiRoot = root;
            Diagnostics.Profiling.Zone.End("Settings.CreateWindow");

            _categories = (StackPanelControl)root.FindByName("Categories");
            _heading = (LabelControl)root.FindByName("Heading");
            _rows = (StackPanelControl)root.FindByName("Rows");
            _apply = root.FindByName("Apply");
            _applyShut = root.FindByName("ApplyShut");
            RefreshApply();

            root.FitTo(window.os.windowSize);

            Diagnostics.Profiling.Zone.Start("Settings.ShowCategory");
            ShowCategory(FirstCategory());
            Diagnostics.Profiling.Zone.End("Settings.ShowCategory");
            BeginKeys(window, root.FindByName("Page"));

            AGlfwWindow._glfw.GetWindowPos(source.os.handle, out int sx, out int sy);
            AGlfwWindow._glfw.GetWindowSize(source.os.handle, out int sw, out int sh);
            window.os.SetPosition(sx + (sw - (int)width) / 2, sy + (sh - (int)height) / 2);

            Diagnostics.Profiling.Zone.Start("Settings.Show");
            window.os.Show();
            window.os.Focus();
            window.os.SeedIsInWindow();
            Diagnostics.Profiling.Zone.End("Settings.Show");
        }

        [A_XSDActionDependency("Settings.Open", "UI", "Opens the settings screen over the window that asked")]
        public static void Open() => Open(UIActions.Invoking());

        // Saving is what applies — the rows already hold the new values, so this is where OnChanged
        // fires and the user's file is written.
        [A_XSDActionDependency("Settings.Save", "UI", "Applies and writes the settings screen, then closes it")]
        public static void Save()
        {
            RenderWindow window = UIActions.Invoking();
            Commit();
            if (window != null) WindowActions.Close(window);
        }

        [A_XSDActionDependency("Settings.Apply", "UI", "Applies and writes the settings screen, keeping it open")]
        public static void Apply() => Commit();

        [A_XSDActionDependency("Settings.ShowCategory", "UI", "Shows the settings category that was clicked")]
        public static void ShowCategory()
        {
            if (ItemList.TryItem(UIEngine.pressTarget, out SettingsCategory category)) ShowSoon(category.name);
        }

        private static void Commit()
        {
            SettingsRegistry.Commit();
            _keybindsMoved = false;
            RefreshApply();
        }

        // Shuts Apply when nothing moved since the last commit.
        private static void RefreshApply()
        {
            if (_apply == null || _applyShut == null) return;
            if (_keybindsMoved || SettingsRegistry.Pending())
            {
                _applyShut.Hide();
                _apply.Show();
            }
            else
            {
                _apply.Hide();
                _applyShut.Show();
            }
        }

        #region ---- keys ----
        // Lets keys walk the categories, and the page of the one shown, while the screen is worked in.
        private static void BeginKeys(RenderWindow window, Control page)
        {
            Control? before = UIEngine.activeControl;
            Control categories = _categories!;
            UIEngine.SetActiveControl(categories);

            KeyWalker walker = KeyWalker.Begin(categories, ShownCategory());
            walker.isUsed = () => !window.closeRequested && ReferenceEquals(UIEngine.WindowOf(UIEngine.activeControl), window);
            walker.onRight = () =>
            {
                if (!ReferenceEquals(walker.within, categories)) return;

                if (ItemList.TryItem(walker.current, out SettingsCategory category) && category.name != _category) ShowCategory(category.name);
                walker.Walk(page);
            };
            walker.onLeft = () => { if (ReferenceEquals(walker.within, page)) walker.Walk(categories, ShownCategory()); };
            walker.onCancel = () =>
            {
                if (ReferenceEquals(walker.within, page)) walker.Walk(categories, ShownCategory());
                else WindowActions.Close(window);
            };
            // the closed screen's controls leave the contexts later in this tick
            walker.onEnded = () => Engine.Post(() =>
            {
                if (UIEngine.activeControl == null && before is { destroyed: false }) UIEngine.SetActiveControl(before);
            });
        }

        private static Control? ShownCategory()
        {
            for (int i = 0; i < named.Count; i++)
                if (named[i].isShown) return (Control)_categories!.children[i];

            return null;
        }
        #endregion

        #region ---- rows ----
        // Puts the categories in named: the app's, then Advanced, then the ultra advanced ones while they are on.
        private static void CollectCategories()
        {
            named.Clear();
            AdvancedSettings advanced = SettingsRegistry.Get<AdvancedSettings>();
            CollectGroups(advanced, false);

            AddCategory(keybindsCategory, false);
            if (FileAssociations.enabled) AddCategory(fileTypesCategory, false);
            if (collectAccounts != null) AddCategory(accountsCategory, false);

            AddCategory(NameOf(typeof(AdvancedSettings)), false);
            if (advanced.ultra.on) CollectGroups(advanced, true);
        }

        private static void CollectGroups(AdvancedSettings advanced, bool isUltra)
        {
            foreach (ISettingsGroup group in SettingsRegistry.Groups.Values)
                if (group is SettingCategory category && category != advanced && category.isUltraAdvanced == isUltra)
                    AddCategory(NameOf(group.GetType()), isUltra);
        }

        private static void AddCategory(string name, bool isUltra) => named.Add(new SettingsCategory(name, name == _category, isUltra));

        private static string FirstCategory()
        {
            CollectCategories();
            return named[0].name;
        }

        private static string NameOf(Type type) =>
            type.GetCustomAttribute<A_XSDTypeAttribute>(false)?.Name ?? type.Name;

        // Shows a category after the click that asked for it, unless the screen has closed.
        private static void ShowSoon(string category) =>
            Engine.Post(() => { if (_rows?.destroyed == false) ShowCategory(category); });

        // Shows a category's rows again after what they show changed, when it is the one on screen.
        public static void Reshow(string category) =>
            Engine.Post(() => { if (_rows?.destroyed == false && _category == category) ShowCategory(category); });

        internal static void ShowCategory(string category)
        {
            _category = category;
            _heading!.text = category;
            FillCategories();

            shown.Clear();
            if (category == keybindsCategory) CollectKeybinds();
            else if (category == fileTypesCategory) CollectFileTypes();
            else if (category == accountsCategory) collectAccounts?.Invoke(shown);
            else CollectSettings(category);

            ReadOnlySpan<SettingRow> items = CollectionsMarshal.AsSpan(shown);
            _rows!.Fill<SettingRow>(items);

            List<Entity> rows = _rows.children;
            for (int i = 0; i < items.Length; i++)
                Wire(((Control)rows[i]).FindByName("Editor"), in items[i]);
        }

        private static void FillCategories()
        {
            Diagnostics.Profiling.Zone.Start("Settings.Categories");
            CollectCategories();
            _categories!.Fill<SettingsCategory>(CollectionsMarshal.AsSpan(named));
            Diagnostics.Profiling.Zone.End("Settings.Categories");
        }

        // An App-scoped setting is the build's decision, so it is not shown at all rather than shown
        // and refused.
        private static void CollectSettings(string category)
        {
            bool showsUltra = SettingsRegistry.Get<AdvancedSettings>().ultra.on;
            foreach (ISettingsGroup group in SettingsRegistry.Groups.Values)
            {
                if (group is not SettingCategory settings || NameOf(group.GetType()) != category) continue;

                foreach (Setting setting in settings.settings)
                {
                    if (setting.scope == SettingScope.App) continue;

                    bool isUltra = settings.isUltraAdvanced || setting.isUltraAdvanced;
                    if (isUltra && !showsUltra) continue;

                    foreach (MemberInfo member in Setting.ValueMembers(setting.GetType()))
                        shown.Add(Row(category,
                            $"{SettingCategory.NameOf(setting)} {member.GetCustomAttribute<A_XSDElementPropertyAttribute>().Name}",
                            setting, member, isUltra));
                }
            }
        }

        // A locked bind is the build's, so it reads as text with nothing to press.
        private static void CollectKeybinds()
        {
            InputHandler handler = Engine.inputHandler;
            if (handler == null) return;

            foreach (KeybindDefinition bind in handler.gestureMatcher.ActiveBinds)
            {
                if (bind.actionName.Length == 0) continue;
                if (bind.access == KeybindAccess.Locked)
                {
                    ReadModifiers(bind);
                    shown.Add(new SettingRow(keybindsCategory, shown.Count, SettingEditor.Locked, ActionWords(bind.actionName),
                        text: KeyCaptureControl.Describe(bind.trigger, CollectionsMarshal.AsSpan(modifierKeys))));
                }
                else shown.Add(new SettingRow(keybindsCategory, shown.Count, SettingEditor.Keys, ActionWords(bind.actionName),
                    text: ClashOf(bind, handler.gestureMatcher.ActiveBinds), bind: bind));
            }
        }

        // "Text.CaretLeft" -> "Text: caret left".
        private static string ActionWords(string actionName)
        {
            int dot = actionName.IndexOf('.');
            return dot < 0 ? Words(actionName) : $"{actionName[..dot]}: {Words(actionName[(dot + 1)..]).ToLowerInvariant()}";
        }

        // Names the first other action on a bind's keys that can fire where it does; empty with none.
        private static string ClashOf(KeybindDefinition bind, IReadOnlyList<KeybindDefinition> binds)
        {
            int editor = EditorOf(bind.actionName);
            for (int i = 0; i < binds.Count; i++)
            {
                KeybindDefinition other = binds[i];
                if (other == bind || other.actionName == bind.actionName || !GestureMatcher.HasSameCombo(bind, other)) continue;

                int otherEditor = EditorOf(other.actionName);
                if (editor == 0 || otherEditor == 0 || editor == otherEditor) return $"Also used by {ActionWords(other.actionName)}";
            }
            return "";
        }

        // Which kind of editor an action works in, as only one has the focus; 0 for one that works anywhere.
        private static int EditorOf(string actionName) => actionName.AsSpan(0, Math.Max(0, actionName.IndexOf('.'))) switch
        {
            "Text" or "Math" => 1,
            "Sheet" => 2,
            "Planner" => 3,
            _ => 0
        };

        // A claim row per registered type, then one for all of them.
        private static void CollectFileTypes()
        {
            bool allDefault = true;
            foreach (FileType type in FileAssociations.Registered)
            {
                bool isDefault = FileAssociations.IsDefault(type);
                allDefault &= isDefault;
                shown.Add(new SettingRow(fileTypesCategory, shown.Count, isDefault ? SettingEditor.Claimed : SettingEditor.Claim,
                    $"{type.description} ({type.suffix})", text: "Make default", claim: () => FileAssociations.Claim(type)));
            }

            shown.Add(new SettingRow(fileTypesCategory, shown.Count, allDefault ? SettingEditor.Claimed : SettingEditor.Claim,
                "All types", text: "Make default for all", claim: FileAssociations.ClaimAll));
        }

        // The editor a member's type asks for. An enum restricted by [A_XSDDomain] offers the
        // domain's variants, which is the same set the loader would accept.
        private static SettingRow Row(string category, string caption, Setting setting, MemberInfo member, bool isUltra)
        {
            Type memberType = XmlReflection.MemberType(member);
            object current = XmlReflection.GetMember(member, setting);
            int index = shown.Count;

            if (setting is UltraAdvancedSetting ultra)
                return new SettingRow(category, index, SettingEditor.Toggle, "Ultra advanced settings", isChecked: ultra.on, setting: setting, member: member);

            if (memberType == typeof(bool))
                return new SettingRow(category, index, SettingEditor.Check, caption, isChecked: (bool)current, setting: setting, member: member, isUltra: isUltra);

            if (memberType.IsEnum)
            {
                Type domain = A_XSDDomainAttribute.DomainOf(member) ?? memberType;

                string[] names = Enum.GetNames(domain);
                if (names.Length >= 2 && names.Length <= 4)
                {
                    string[] words = new string[names.Length];
                    for (int i = 0; i < names.Length; i++)
                        words[i] = Words(names[i]);
                    return new SettingRow(category, index, SettingEditor.Switch, caption, options: string.Join(",", words),
                        selected: Array.IndexOf(names, current?.ToString()), setting: setting, member: member, isUltra: isUltra);
                }

                return new SettingRow(category, index, SettingEditor.Pick, caption, current?.ToString() ?? "", string.Join(",", names),
                    setting: setting, member: member, isUltra: isUltra);
            }

            if (setting is PaletteSetting paletteSetting)
                return new SettingRow(category, index, SettingEditor.Pick, caption, paletteSetting.name, string.Join(",", Palettes.Names),
                    setting: setting, member: member);

            if (setting is DeviceSetting device)
                return ChoiceRow(category, "Graphics Device", device.name, "Automatic", Renderer.deviceNames, setting, member);

            if (setting is MonitorSetting monitor)
                return ChoiceRow(category, "Display", monitor.name, "Primary display", AGlfwWindow.MonitorNames(), setting, member);

            return new SettingRow(category, index, SettingEditor.Text, caption, current?.ToString() ?? "", setting: setting, member: member, isUltra: isUltra);
        }

        // A choice of names, the first standing for none saved. A saved part of a name shows as the name it matches.
        private static SettingRow ChoiceRow(string category, string caption, string saved, string unset, string[] names, Setting setting, MemberInfo member)
        {
            string[] choices = new string[names.Length + 1];
            choices[0] = unset;
            int count = 1;
            for (int i = 0; i < names.Length; i++)
                if (!string.IsNullOrWhiteSpace(names[i]) && Array.IndexOf(choices, names[i], 1, count - 1) < 0)
                    choices[count++] = names[i];
            Array.Resize(ref choices, count);

            string shownName = string.IsNullOrWhiteSpace(saved) ? unset : saved;
            if (shownName != unset)
                for (int i = 1; i < choices.Length; i++)
                    if (choices[i].Contains(saved, StringComparison.OrdinalIgnoreCase))
                    {
                        shownName = choices[i];
                        break;
                    }

            return new SettingRow(category, shown.Count, SettingEditor.Choice, caption, shownName, setting: setting, member: member, choices: choices);
        }

        // "LastVault" -> "Last vault".
        private static string Words(string name)
        {
            System.Text.StringBuilder words = new System.Text.StringBuilder();
            for (int i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsUpper(name[i])) words.Append(' ').Append(char.ToLowerInvariant(name[i]));
                else words.Append(name[i]);
            }
            return words.ToString();
        }

        // Puts a bind's modifier keys in modifierKeys.
        private static void ReadModifiers(KeybindDefinition bind)
        {
            modifierKeys.Clear();
            List<KeybindModifier> held = bind.modifiers;
            for (int i = 0; i < held.Count; i++)
                modifierKeys.Add(held[i].key);
        }
        #endregion

        #region ---- editors ----
        [A_XSDActionDependency("Settings.ResetKeys", "UI", "Puts the keybind of the pressed row back on the keys it shipped with")]
        public static void ResetKeys()
        {
            if (ItemList.TryItem(UIEngine.pressTarget, out SettingRow row) && row.bind is KeybindDefinition bind)
                Move(bind, bind.shippedTrigger, bind.shippedModifiers);
        }

        // Rebinds and remembers it, then shows the rows again for the clashes it makes or ends.
        private static void Move(KeybindDefinition bind, Keys trigger, List<KeybindModifier> modifiers)
        {
            if (!Engine.inputHandler.gestureMatcher.Rebind(bind, trigger, modifiers)) return;

            SettingsRegistry.Get<InputBindings>().Remember(bind);
            _keybindsMoved = true;
            RefreshApply();
            ShowSoon(keybindsCategory);
        }

        // Points a row's editor at what it changes.
        private static void Wire(Control editor, in SettingRow row)
        {
            Setting? setting = row.setting;
            MemberInfo? member = row.member;

            switch (row.editor)
            {
                case SettingEditor.Check:
                    ((CheckBoxControl)editor).onChanged = value =>
                    {
                        XmlReflection.SetMember(member!, setting!, value);
                        RefreshApply();
                    };
                    break;

                case SettingEditor.Toggle:
                    ((ToggleSwitchControl)editor).onChanged = value =>
                    {
                        XmlReflection.SetMember(member!, setting!, value);
                        RefreshApply();
                        Engine.Post(() => { if (_categories?.destroyed == false) FillCategories(); });
                    };
                    break;

                case SettingEditor.Switch:
                    Type switched = XmlReflection.MemberType(member!);
                    string[] names = Enum.GetNames(A_XSDDomainAttribute.DomainOf(member!) ?? switched);
                    ((SwitchControl)editor).onChanged = index =>
                    {
                        XmlReflection.SetMember(member!, setting!, Enum.Parse(switched, names[index]));
                        RefreshApply();
                    };
                    break;

                case SettingEditor.Pick:
                    Type picked = XmlReflection.MemberType(member!);
                    if (picked.IsEnum)
                        ((DropdownControl)editor).onPicked = value =>
                        {
                            XmlReflection.SetMember(member!, setting!, Enum.Parse(picked, value));
                            RefreshApply();
                        };
                    else
                    {
                        PaletteSetting paletteSetting = (PaletteSetting)setting!;
                        ((DropdownControl)editor).onPicked = value =>
                        {
                            paletteSetting.name = value;
                            RefreshApply();
                            Palettes.Switch(Palettes.Get(value)!);
                        };
                    }
                    break;

                case SettingEditor.Choice:
                    DropdownControl dropdown = (DropdownControl)editor;
                    string[] choices = row.choices!;
                    dropdown.options = choices;
                    dropdown.onPicked = value =>
                    {
                        XmlReflection.SetMember(member!, setting!, value == choices[0] ? "" : value);
                        RefreshApply();
                    };
                    break;

                case SettingEditor.Text:
                    TextBoxControl field = (TextBoxControl)editor;
                    Type typed = XmlReflection.MemberType(member!);
                    field.onCommit = text =>
                    {
                        try
                        {
                            XmlReflection.SetMember(member!, setting!,
                                TypeDescriptor.GetConverter(typed).ConvertFromInvariantString(text));
                        }
                        catch (Exception)
                        {
                            Log.Warn($"'{text}' is not a valid {typed.Name} — keeping {XmlReflection.GetMember(member!, setting!)}.");
                            field.text = XmlReflection.GetMember(member!, setting!)?.ToString() ?? "";
                        }
                        RefreshApply();
                    };
                    break;

                case SettingEditor.Keys:
                    KeybindDefinition bind = row.bind!;
                    KeyCaptureControl capture = (KeyCaptureControl)editor;
                    ReadModifiers(bind);
                    capture.SetCombo(bind.trigger, CollectionsMarshal.AsSpan(modifierKeys));
                    capture.onCaptured = (trigger, held) =>
                    {
                        List<KeybindModifier> bound = new List<KeybindModifier>(held.Count);
                        for (int i = 0; i < held.Count; i++)
                            bound.Add(new KeybindModifier { key = held[i] });
                        Move(bind, trigger, bound);
                    };
                    break;

                case SettingEditor.Claim:
                    Action claim = row.claim!;
                    editor.RegisterOnRelease(_ =>
                    {
                        claim();
                        ShowSoon(fileTypesCategory);
                        return true;
                    });
                    break;

                case SettingEditor.SignIn:
                case SettingEditor.SigningIn:
                case SettingEditor.SignedIn:
                    Action press = row.claim!;
                    editor.RegisterOnRelease(_ =>
                    {
                        press();
                        return true;
                    });
                    break;
            }
        }
        #endregion
    }
}
