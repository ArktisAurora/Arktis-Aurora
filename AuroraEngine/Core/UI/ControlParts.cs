using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Registry.Assets;
using ArctisAurora.EngineWork.Registry;
using System.Xml.Linq;

namespace ArctisAurora.Core.UI
{
    // What a control made of parts starts out with: its element in the "controls" document, read once and compiled.
    internal static class ControlParts
    {
        private static Dictionary<Type, Action<Control>>? builders;

        // Gives a new control the attributes and children written for its type.
        internal static void Build(Control control)
        {
            builders ??= Load();
            builders[control.GetType()](control);
        }

        private static Dictionary<Type, Action<Control>> Load()
        {
            XElement root = DataFiles.LoadXml(AssetRegistries.GetAsset<UIDocumentAsset>("controls").path);
            Dictionary<Type, Action<Control>> loaded = new Dictionary<Type, Action<Control>>(8);
            foreach (XElement element in root.Elements())
            {
                Type type = AnyXMLType.FindType(element.Name.LocalName) ?? throw new Exception($"<{element.Name.LocalName}> in the controls document is no known element.");
                loaded.Add(type, ItemTemplate.PartsOf(element, type));
            }
            return loaded;
        }
    }
}
