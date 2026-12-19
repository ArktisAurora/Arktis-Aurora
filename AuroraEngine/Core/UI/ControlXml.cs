using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Registry.Assets;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.EngineWork.Registry;
using System.Collections;
using System.ComponentModel;
using System.Reflection;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI
{
    public partial class Control
    {
        // Every [A_XSDActionDependency] in the process, scanned once and shared by every load.
        private static (MethodInfo method, A_XSDActionDependencyAttribute attr)[] TaggedActions => EngineTypes.Actions;

        // Builds a tree from a document named in the uiDocuments registry.
        public static Control ParseXML(string document)
        {
            UIDocumentAsset asset = AssetRegistries.GetAsset<UIDocumentAsset>(document);
            return Parse(DataFiles.LoadXml(asset.path));
        }

        // Builds a tree from a document's root element, which names its own type.
        internal static Control Parse(XElement root)
        {
            Control control = (Control)Activator.CreateInstance(AnyXMLType.FindType(root.Name.LocalName));
            ResolveAttributes(root, control);

            // A root has no parent to be arranged by, so it starts at its authored size and the
            // window's FitTo replaces that on the first resize.
            if (control is WindowRoot window)
            {
                window.WriteArranged(new LayoutRect(0, 0, window.preferredWidth, window.preferredHeight));
                UIEngine.RegisterDirtyRoot(window);
            }

            RecursiveParse(root, control);
            return control;
        }

        // Builds a context menu from a menu document.
        internal static ContextMenu ParseMenu(string path)
        {
            ContextMenu menu = new ContextMenu();
            RecursiveParse(DataFiles.LoadXml(path), menu);
            return menu;
        }

        private static void RecursiveParse(XElement root, object owner)
        {
            foreach (XElement element in root.Elements())
            {
                Type type = AnyXMLType.FindType(element.Name.LocalName);
                if (type == typeof(ItemTemplate))
                {
                    if (owner is not ContainerControl container) throw new Exception($"{owner.GetType().Name} cannot hold a <Template>; put it in a <StackPanel>, <WrapPanel> or <Container>.");
                    container.AddTemplate(new ItemTemplate(element));
                    continue;
                }
                object control = Activator.CreateInstance(type);
                ResolveAttributes(element, control);

                // Not a control — the owner holds it in the one List<> whose element type accepts it.
                if (!typeof(Control).IsAssignableFrom(type))
                {
                    IList list = (IList)ListFor(owner.GetType(), type).GetValue(owner);

                    list.Add(control);
                    RecursiveParse(element, control);
                    continue;
                }
                ((Control)owner).AddChild((Control)control);
                RecursiveParse(element, control);
            }
        }

        private static void ResolveAttributes(XElement root, object topControl)
        {
            foreach (XAttribute attribute in root.Attributes())
            {
                if (!Resolve(topControl.GetType(), attribute, out MemberInfo member, out object value)) continue;

                if (value is Delegate handler) value = Delegate.Combine((Delegate?)XmlReflection.GetMember(member, topControl), handler)!;
                XmlReflection.SetMember(member, topControl, value);
            }
        }

        #region ---- elements and attributes ----
        // The member an attribute sets and the value it gives it; false when the type has no such attribute.
        internal static bool Resolve(Type type, XAttribute attribute, out MemberInfo member, out object value)
        {
            member = MemberFor(type, attribute.Name.LocalName)!;
            value = null!;
            if (member == null) return false;

            Type memberType = XmlReflection.MemberType(member);
            if (memberType == typeof(Action)) value = ActionNamed(attribute.Value);
            else if (memberType == typeof(Func<PointerEvent, bool>))
            {
                Action bound = ActionNamed(attribute.Value);
                Func<PointerEvent, bool> handler = _ => { bound(); return true; };
                value = handler;
            }
            else if (memberType.IsEnum) value = Enum.Parse(memberType, attribute.Value, true);
            else value = TypeDescriptor.GetConverter(memberType).ConvertFromInvariantString(attribute.Value)!;
            return true;
        }

        // The member of a type that an XML attribute of this name sets.
        internal static MemberInfo? MemberFor(Type type, string attribute)
        {
            MemberInfo[] members = type.GetMembers(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < members.Length; i++)
            {
                // Attribute.GetCustomAttribute, not MemberInfo's — the latter ignores `inherit`
                // on a property, so an override reads as unannotated and its attribute is
                // dropped without a word.
                if (Attribute.GetCustomAttribute(members[i], typeof(A_XSDElementPropertyAttribute), true) is A_XSDElementPropertyAttribute known
                    && string.Equals(known.Name, attribute, StringComparison.OrdinalIgnoreCase)) return members[i];
            }
            return null;
        }

        // The List<> an owner holds an element that is not a control in.
        internal static FieldInfo ListFor(Type owner, Type held)
        {
            FieldInfo[] fields = owner.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            for (int i = 0; i < fields.Length; i++)
            {
                Type type = fields[i].FieldType;
                if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) && type.GetGenericArguments()[0].IsAssignableFrom(held)) return fields[i];
            }
            throw new Exception($"{owner.Name} holds no {held.Name}.");
        }

        private static Action ActionNamed(string name)
        {
            (MethodInfo method, A_XSDActionDependencyAttribute attr)[] actions = TaggedActions;
            for (int i = 0; i < actions.Length; i++)
                if (string.Equals(actions[i].attr.Name, name, StringComparison.OrdinalIgnoreCase)) return (Action)Delegate.CreateDelegate(typeof(Action), actions[i].method);

            throw new Exception($"Action method '{name}' not found in A_XSDActionDependency.");
        }
        #endregion
    }
}
