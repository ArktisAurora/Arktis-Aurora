using ArctisAurora.Core.Filing;

namespace ArctisAurora.Core.UI.Files
{
    // One row of a file browser.
    public readonly struct FileItem : IListItem
    {
        public readonly FileObject file;
        public readonly string name;

        // how many folders it is in, counted from the root
        public readonly int depth;

        public readonly string icon;
        public readonly PaletteRole iconRole;
        public readonly string? menu;

        // a folder's state; isTurning while its chevron turns to it
        public bool isOpen { get; init; }
        public bool isTurning { get; init; }
        public bool isLocked { get; init; }

        public bool isCurrent { get; init; }
        public PaletteRole ground => isCurrent ? PaletteRole.SubField : PaletteRole.Clear;
        public AccentRole accent => isCurrent ? AccentRole.Row : AccentRole.None;

        public bool isFolder => file.type == FileObject.FileType.Directory;
        public string chevron => isOpen ? "chevron-down" : "chevron-right";
        public string turn => !isTurning ? "" : isOpen ? "expander-open" : "expander-close";

        public object Key => file.path;

        public FileItem(FileObject file, string name, int depth, string icon, PaletteRole iconRole, string? menu)
        {
            this.file = file;
            this.name = name;
            this.depth = depth;
            this.icon = icon;
            this.iconRole = iconRole;
            this.menu = menu;
        }
    }
}
