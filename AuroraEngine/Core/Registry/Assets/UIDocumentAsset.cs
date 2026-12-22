using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using System.Xml.Linq;

namespace ArctisAurora.Core.Registry.Assets
{
    [A_XSDType("UIDocumentAsset", "AssetRegistry")]
    public class UIDocumentAsset : AbstractAsset
    {
        public string name = string.Empty;
        public string path = string.Empty;
        private XElement? root;

        public UIDocumentAsset() { }

        // Resolves only; Root reads the XML once. Each window builds its own tree from it.
        public override void Load(string name, string source)
        {
            this.name = name;
            path = VirtualFileSystem.ResolveFile(source);
        }

        internal XElement Root => root ??= DataFiles.LoadXml(path);
    }
}
