using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.Tex;
using ArctisAurora.EngineWork;
using System.Numerics;

namespace ArctisAurora.Core.UI.Containers.Workspace
{
    // Where a window's panes go. The document declares what fills it on a first run; the saved session
    // fills it on every run after that.
    [A_XSDType("Workspace", "UI", maxChildren: 1)]
    public class WorkspaceControl : ContainerControl
    {
        private const string firstCategory = "Format";

        [A_XSDElementProperty("Default", "UI", "UI document built into this workspace when the session has nothing for its window.")]
        public string defaultDocument = "";

        [A_XSDElementProperty("Pane", "UI", "UI document holding one empty pane, which a restored session splits to rebuild its arrangement.")]
        public string paneDocument = "";

        // the editing bar's picked category
        public string ribbonCategory = firstCategory;

        // the pane last worked in
        internal TabViewControl? lastFocused;

        public WorkspaceControl()
        {
            alpha = 0f;
        }

        // The pane tree, or null while there is none.
        public Control? content => children.Count > 0 ? children[0] as Control : null;

        #region ---- filling ----
        // The authored arrangement, for a window the session has nothing to say about.
        public void LoadDefault()
        {
            if (string.IsNullOrEmpty(defaultDocument)) return;

            Fill(ParseXML(defaultDocument));
        }

        // One empty pane carrying this workspace's authored chrome. A restored arrangement is built
        // by splitting it, and SplitViewControl copies that chrome onto every pane it makes.
        public TabViewControl LoadPane()
        {
            if (string.IsNullOrEmpty(paneDocument)) return null;
            if (ParseXML(paneDocument) is not TabViewControl pane) return null;

            Fill(pane);
            return pane;
        }

        private void Fill(Control panes)
        {
            ribbonCategory = firstCategory;
            AddChild(panes);
        }
        #endregion

        #region ---- finding ----
        // The workspace in a window's tree, or null for a window that declares none.
        public static WorkspaceControl In(Control control)
        {
            if (control == null) return null;
            if (control is WorkspaceControl workspace) return workspace;

            foreach (Entity child in control.children)
                if (child is Control childControl && In(childControl) is WorkspaceControl found)
                    return found;

            return null;
        }

        // The workspace of the window a control is in, or null in a window without one.
        internal static WorkspaceControl? Beside(Control control)
        {
            Control root = control;
            while (root.parent is Control up) root = up;
            return In(root);
        }

        // The workspace a control sits in, or null outside every one.
        public static WorkspaceControl? Of(Control? control)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (c is WorkspaceControl workspace) return workspace;

            return null;
        }

        // The pane last worked in, else the first.
        public TabViewControl? FocusedView() =>
            lastFocused is TabViewControl last && !last.destroyed && ReferenceEquals(Of(last), this) ? last : FirstView(this);

        // What the focused pane's active tab holds, or null for a tab with no file.
        public IFileEditor? FocusedEditor() =>
            FocusedView()?.activeItem is TabItemControl item ? TabViewControl.FileEditorOf(item) : null;

        private static TabViewControl? FirstView(Control control)
        {
            if (control is TabViewControl view) return view;

            List<Entity> parts = control.children;
            for (int i = 0; i < parts.Count; i++)
                if (parts[i] is Control part && FirstView(part) is TabViewControl found) return found;

            return null;
        }
        #endregion

        // Gives the focused pane's editor the caret, as a click into it would; false when it holds none.
        internal bool FocusEditor()
        {
            switch (FocusedEditor())
            {
                case TexEditorControl tex: tex.source.FocusCaret(); break;
                case DocumentEditorControl note: note.FocusCaret(); break;
                case Control control: UIEngine.SetActiveControl(control); break;
                default: return false;
            }
            return true;
        }

        // The same in the primary window.
        [A_XSDActionDependency("Focus", "Console")]
        private static string Focus() =>
            In(Engine.primary.ui.uiRoot)?.FocusEditor() == true ? "ok" : "error: no editor in the focused pane";

        #region ---- layout ----
        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            float w = preferredWidth > 0 ? preferredWidth : MathF.Max(minWidth, availableSize.X);
            float h = preferredHeight > 0 ? preferredHeight : MathF.Max(minHeight, availableSize.Y);

            content?.Measure(new Vector2(MathF.Max(0, w - padding.totalHorizontal), MathF.Max(0, h - padding.totalVertical)));

            arrange.desired = new Vector2(w, h);
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        protected override void ArrangeCore(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            content?.Arrange(finalRect.Shrink(padding));
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }
        #endregion
    }
}
