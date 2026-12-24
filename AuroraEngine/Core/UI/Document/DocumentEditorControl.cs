using ArctisAurora.Core.Diagnostics;
using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Filing.Serialization;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.Security;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.EditingBar;
using ArctisAurora.Core.UI.Menus;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Planner;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.Core.UI.Tex;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.Core.UI.Windows;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using Image = Arctis.Imaging.Image;
using System.Numerics;
using System.Text;

namespace ArctisAurora.Core.UI.Document
{
    // One open note: the scroll viewport, the document under it, and the session behind that.
    [A_XSDType("DocumentEditor", "UI")]
    public class DocumentEditorControl : ScrollableControl, IContext, IClipboardTarget, IFileEditor, IFindable
    {
        public RichTextDocument activeDocument { get; private set; } = null!;
        public DocumentEditSession session { get; private set; }

        public string? path => session?.path;
        bool IFileEditor.isDirty => session?.isDirty == true;

        [A_XSDElementProperty("CaretColorHex", "UI", "Color of the insertion caret.")]
        public string? caretColorHex
        {
            get => field;
            set { field = value; if (content != null) content.caretColorHex = value; }
        }

        [A_XSDElementProperty("SelectionColorHex", "UI", "Ground of the selection highlight behind the text.")]
        public string? selectionColorHex
        {
            get => field;
            set { field = value; if (content != null) content.selectionColorHex = value; }
        }

        private static readonly LogChannel Log = LogChannel.For("UI");

        private const float autoScrollRate = 0.25f;

        private DocumentControl content;
        private NotePropertiesControl? properties;

        // honoured at the end of Arrange, once every block has this frame's lines
        private bool scrollToCaretPending;
        private SessionTab? pendingView;

        // Context menu conditions on the caret of the editor at or above a control.
        static DocumentEditorControl()
        {
            ContextMenus.RegisterCondition("table-cell", c => ContentOf(c)?.caretBlock?.parent is StackPanelControl { parent: TableControl });
            ContextMenus.RegisterCondition("outside-table", c => ContentOf(c) is DocumentControl d && d.caretBlock?.parent == d);
            ContextMenus.RegisterCondition("picture-selected", c => ContentOf(c)?.SelectedPicture(out _, out _) == true);
            ContextMenus.RegisterCondition("formula-selected", c => ContentOf(c)?.SelectedMath(out _, out _) == true);
            ContextMenus.RegisterCondition("list-task", c => ContentOf(c)?.parent is DocumentEditorControl { IsInTask: true });
        }

        private static DocumentControl? ContentOf(Control control)
        {
            for (Control? c = control; c != null; c = c.parent as Control)
                if (c is DocumentEditorControl editor) return editor.content;
            return null;
        }

        public DocumentEditorControl()
        {
            scrollDirection = ScrollDirection.Both;
            overscroll = 0.5f;
            alpha = 0f;
            SheetBook.changed += BookChanged;
        }

        public override void OnDestroy()
        {
            SheetBook.changed -= BookChanged;
            tasks?.Close();
            if (activeDocument != null) activeDocument.changed -= NoteChanged;
            ReleaseSession();
            base.OnDestroy();
        }

        // what the editing bar's tools do here, made the first time a bar asks
        public BarFunctions? bar => listView != null ? listView.bar : field ??= new DocumentBar(this);

        // goes up with every change to the note
        internal int version { get; private set; }

        // the caret's place, and the block and version it was counted at
        private CaretPlace counted;
        private BlockControl? countedBlock;
        private int countedVersion;

        public CaretPlace place
        {
            get
            {
                if (listView != null) return default;

                BlockControl? block = content?.caretBlock;
                if (ReferenceEquals(block, countedBlock) && version == countedVersion) return counted;

                countedBlock = block;
                countedVersion = version;
                counted = block == null ? default : content!.PlaceOf(block, Source || Kind == FileKind.PlainText);
                return counted;
            }
        }

        // plain text view: pageless at the viewport's width, no properties header
        private static readonly float barePadMm = 8f / PageLayout.PxPerMm;
        [A_XSDElementProperty("Bare", "UI", "Shows the text alone, as wide as the view: no page and no properties.")]
        public bool bare
        {
            get => field;
            set
            {
                if (field == value) return;
                field = value;
                scrollDirection = value ? ScrollDirection.Vertical : ScrollDirection.Both;
                if (activeDocument == null) return;

                SessionTab view = ViewState();
                if (session != null && session.lead == content) session.lead = null;
                LoadDocument(activeDocument);
                RestoreView(view);
            }
        }

        [A_XSDElementProperty("Plain", "UI", "Draws every picture as a plain box and never loads one. Set before a note is loaded.")]
        public bool isPlain;

        private void BookChanged(SheetDocument? edited) => content?.RefreshSheetLinks();

        private void NoteChanged(NoteChange change)
        {
            version++;
            if (change.kind == NoteChangeKind.Replaced)
            {
                Control? active = UIEngine.activeControl;
                while (active != null && active != this) active = active.parent as Control;

                SessionTab view = ViewState();
                if (session != null && session.lead == content) session.lead = null;
                LoadDocument(activeDocument);
                RestoreView(view);
                if (active != null) FocusCaret();
                return;
            }
            if (change.kind == NoteChangeKind.Palette) ApplyPalette();
            else if (change.kind == NoteChangeKind.List)
            {
                properties?.RefreshSoon();
                SetTicking(IsList);
                if (parent is TabItemControl { parent: TabViewControl strip }) Engine.Post(() => { if (!strip.destroyed) strip.ShowTabs(); });
                if (session?.lead == content) Engine.Post(ListMarks.Raise);
                if (!IsList) ShowList(null);
            }
            else if (change.kind is NoteChangeKind.Properties or NoteChangeKind.ReadOnly && session?.lead != content) properties?.Refresh();
        }

        [A_XSDElementProperty("Source", "UI", "Engine-XML note file to load into the editor.")]
        public string source
        {
            get => field;
            set
            {
                field = value;
                if (!string.IsNullOrEmpty(value))
                    LoadPath(value);
            }
        }

        // Normalized, because the session's path is what identifies an open note: a Source authored
        // relative to the documents folder resolves through Path.Combine, which leaves the ".."
        // segments in, and would not string-match the same file reached from a folder listing.
        public void LoadPath(string nameOrPath)
        {
            string path = Path.GetFullPath(Path.IsPathRooted(nameOrPath) ? nameOrPath : Paths.Doc(nameOrPath));
            ReleaseSession();

            session = NoteSessions.Open(path);
            LoadDocument(session.document);
        }

        // A session of the caller's own, kept out of NoteSessions.
        public void LoadSession(DocumentEditSession own)
        {
            ReleaseSession();
            session = own;
            LoadDocument(session.document);
        }

        private void ReleaseSession()
        {
            if (session == null) return;
            content?.LeftHeading();
            if (session.lead == content) session.lead = null;
            NoteSessions.Close(session);
            session = null;
        }

        public void LoadDocument(RichTextDocument document)
        {
            if (activeDocument != null) activeDocument.changed -= NoteChanged;
            activeDocument = document;
            document.changed += NoteChanged;
            SetTicking(IsList);
            version++;

            // Only the content: the scroll thumbs are children too, and the fields holding them are
            // never rebuilt.
            viewSwitch?.Finish();
            viewSwitch?.Destroy();
            viewSwitch = null;
            CloseList();
            content?.Destroy();

            if (Source) document.layout.page = new PageLayout { mode = PageMode.Pageless };

            content = new DocumentControl
            {
                blockSpacing = document.layout.blockSpacing,
                page = bare ? new PageLayout { mode = PageMode.Pageless, marginTop = barePadMm, marginBottom = barePadMm, marginLeft = barePadMm, marginRight = barePadMm } : document.layout.Page,
                fitWidth = bare,
                isPlain = isPlain,
                zoom = zoomOverride ?? DocumentZoom,
                document = document,
                caretColorHex = caretColorHex,
                selectionColorHex = selectionColorHex,
                undo = session?.undo,
                session = session,
                alpha = 0f
            };
            AddChild(content);
            if (session != null && session.lead == null) session.lead = content;

            FileKind? kind = Kind;
            content.plainText = kind == FileKind.PlainText || Source;
            content.readOnly = document.readOnly;
            properties = !bare && !Source && kind is FileKind.Markdown or FileKind.Note ? new NotePropertiesControl(this, kind == FileKind.Markdown) : null;
            if (properties != null)
            {
                ExpanderControl expander = new ExpanderControl();
                expander.AddChild(properties);
                content.header = expander;
            }

            foreach (NoteNode entry in document.blocks)
            {
                if (entry is NoteTable model)
                {
                    TableControl table = new TableControl(model);
                    table.ApplyLayout(document.layout);
                    content.AddChild(table.Hosted());
                    continue;
                }
                if (entry is NoteSealed locked)
                {
                    content.AddChild(new SealedControl(locked));
                    continue;
                }
                if (entry is NoteToc toc)
                {
                    TocControl contents = TocControl.Of(toc);
                    contents.Rebuild(document.Blocks());
                    content.AddChild(contents);
                    continue;
                }

                BlockControl block = new BlockControl((NoteBlock)entry);
                block.StartEffects();
                block.ApplyLayout(document.layout);
                content.AddChild(block);
            }

            ApplyPalette();
        }

        public void Save()
        {
            if (session == null) { onSave?.Invoke(); return; }

            session.Save();
            properties?.Refresh();
            onSaved?.Invoke();
        }

        // Runs after every save of this editor's note.
        public Action? onSaved;

        // This editor's zoom in place of the document zoom setting, or null to follow it.
        public float? zoomOverride
        {
            get => field;
            set
            {
                field = value;
                if (content == null) return;
                content.zoom = value ?? DocumentZoom;
                content.InvalidateLayout();
            }
        }

        public void Repath(string newPath, string name)
        {
            session.Repath(newPath);
            session.document.name = name;
        }

        // What a save does in an editor with no session.
        public Action? onSave;

        #region ---- history ----
        // Every path that changes the document ends here, so the close paths can tell an edited note
        // from one that was only opened.
        public void MarkDirty() => session?.MarkDirty();

        // One user action's worth of edits. A note with no session has no history, and the default
        // scope discards what is pushed into it.
        public EditScope BeginStep(string label, bool join = false) => session != null ? session.undo.Begin(label, join) : default;

        // a loaded note that is not marked ReadOnly
        private bool Writable => content != null && activeDocument?.readOnly != true;

        public void Undo()
        {
            if (session == null || !Writable || !session.undo.Undo()) return;

            content?.DisarmStyle();
            MarkDirty();
            tasks?.Read();
            RequestScrollToCaret();
        }

        public void Redo()
        {
            if (session == null || !Writable || !session.undo.Redo()) return;

            content?.DisarmStyle();
            MarkDirty();
            tasks?.Read();
            RequestScrollToCaret();
        }
        #endregion

        #region ---- search ----
        IFindable? IFileEditor.findable => activeDocument == null ? null : listView != null ? listView : this;

        int IFindable.version => version;

        bool IFindable.canReplace => Writable;

        // the note's blocks as search reads them, and the version they are of
        private FindPiece[] pieces = Array.Empty<FindPiece>();
        private int piecesVersion = -1;

        // A piece per block, at the block's flat index.
        FindPiece[] IFindable.Pieces()
        {
            if (piecesVersion == version) return pieces;

            piecesVersion = version;
            List<NoteBlock> blocks = activeDocument.Blocks();
            pieces = new FindPiece[blocks.Count];
            for (int i = 0; i < blocks.Count; i++)
                pieces[i] = new FindPiece(blocks[i].run.text ?? string.Empty, blocks[i], 0, i, NoteHeadings.IsHeading(blocks[i].stylingType) ? FindPart.Heading : FindPart.Body);
            return pieces;
        }

        string IFindable.WhereOf(in FindPiece piece) => (Source ? "line " : "paragraph ") + (piece.place + 1);

        void IFindable.Mark(FindResult? result, int picked) => content?.MarkFound(result, picked);

        void IFindable.Show(FindResult result, int hit)
        {
            if (content == null) return;

            FindHit shown = result.hits[hit];
            content.Select(new DocumentAddress(shown.piece, shown.start), new DocumentAddress(shown.piece, shown.End));
            RequestScrollToCaret();
            if (!HasFocus()) content.Blur();
        }

        private bool HasFocus()
        {
            for (Control? control = UIEngine.activeControl; control != null; control = control.parent as Control)
                if (ReferenceEquals(control, this)) return true;

            return false;
        }

        // Rewrites the blocks from the first hit's to the last hit's, each from its end back so its hits stay where they are.
        void IFindable.Replace(FindResult result, ReadOnlySpan<int> hits, string replacement)
        {
            if (content == null || !Writable || hits.Length == 0) return;

            FindHit[] replaced = new FindHit[hits.Length];
            for (int i = 0; i < hits.Length; i++) replaced[i] = result.hits[hits[i]];

            int first = replaced[0].piece;
            int last = replaced[^1].piece;
            int block = first;
            int next = 0;
            using (BeginStep("Replace"))
            {
                List<BlockSnapshot> before = content.SnapshotBlocks(first, last);
                activeDocument.ChangeBlocks(first, last, changed =>
                {
                    int from = next;
                    while (next < replaced.Length && replaced[next].piece == block) next++;
                    block++;
                    if (next > from) Replace(changed.run, replaced.AsSpan(from, next - from), result.query, replacement);
                });
                session?.undo.Push(new BlockStateEdit(activeDocument, first, before, content.SnapshotBlocks(first, last)));
            }
            content.DisarmStyle();
            MarkDirty();
        }

        // The new text goes in after a hit's first character and so takes its look.
        private static void Replace(TextRunData run, ReadOnlySpan<FindHit> hits, TextQuery query, string replacement)
        {
            string[] filled = query.Replacements(run.text, hits, replacement);
            for (int i = hits.Length - 1; i >= 0; i--)
            {
                int start = hits[i].start;
                run.InsertText(start + 1, filled[i]);
                run.RemoveText(start + 1 + filled[i].Length, hits[i].length - 1);
                run.RemoveText(start, 1);
            }
        }

        void IFindable.TakeFocus() => FocusCaret();
        #endregion

        #region ---- encryption ----
        // Asks for a new password and seals the note-level entries the caret or selection touches; .axml notes only.
        public void EncryptBlocks()
        {
            if (session == null || !Writable || Source || Kind != FileKind.Note || content.caretBlock == null) return;

            if (!content.OrderedSelection(out DocumentAddress from, out DocumentAddress to))
                from = to = content.AddressOf(content.caretBlock, 0);
            int first = activeDocument.NodeIndexOf(from.block);
            NoteNode[] nodes = activeDocument.blocks[first..(activeDocument.NodeIndexOf(to.block) + 1)];
            if (nodes.Any(n => n.insert != null || n.seal != null || n is NoteSealed)) return;

            PasswordWindow.Ask(UIEngine.WindowOf(this) ?? Engine.primary, "Encrypt blocks", true, null,
                password => Task.Run(() => PasswordKey.Create(password)).ContinueWith(task => Engine.Post(() => Seal(nodes, task.Result))), null);
        }

        private void Seal(NoteNode[] nodes, PasswordKey key)
        {
            int first = session != null && !destroyed ? Array.IndexOf(activeDocument.blocks, nodes[0]) : -1;
            if (first < 0 || first + nodes.Length > activeDocument.blocks.Length || !activeDocument.blocks.AsSpan(first, nodes.Length).SequenceEqual(nodes))
            {
                key.Dispose();
                return;
            }

            NoteSeal seal = new NoteSeal(key);
            SealEdit edit = new SealEdit(activeDocument, first, new NoteSeal?[nodes.Length], Enumerable.Repeat<NoteSeal?>(seal, nodes.Length).ToArray());
            using (BeginStep("Encrypt blocks")) session.undo.Push(edit);
            edit.Redo();
            MarkDirty();
        }

        // Asks for a sealed run's password and puts its entries in its place, one undo step.
        public void UnlockSeal(NoteSealed node, string? error)
        {
            if (session == null) return;

            PasswordWindow.Ask(UIEngine.WindowOf(this) ?? Engine.primary, "Unlock encrypted blocks", false, error, password =>
                Task.Run(() =>
                {
                    PasswordKey? key = NoteSeals.Unlock(node.element, password, out byte[] plain);
                    return (key, plain);
                }).ContinueWith(task =>
                {
                    (PasswordKey? key, byte[] plain) = task.IsCompletedSuccessfully ? task.Result : (null, Array.Empty<byte>());
                    Engine.Post(() => Unsealed(node, key, plain));
                }), null);
        }

        private void Unsealed(NoteSealed node, PasswordKey? key, byte[] plain)
        {
            if (key == null)
            {
                UnlockSeal(node, "Wrong password");
                return;
            }

            int index = session != null && !destroyed ? Array.IndexOf(activeDocument.blocks, node) : -1;
            if (index < 0)
            {
                key.Dispose();
                return;
            }

            NoteHeader header = NoteHeader.Of(activeDocument);
            NodesEdit edit = new NodesEdit(activeDocument, index, [node], NoteSeals.Entries(plain, key), header, header);
            using (BeginStep("Unlock encrypted blocks")) session.undo.Push(edit);
            edit.Redo();
            MarkDirty();
        }
        #endregion

        #region ---- styling ----
        // What a toggle reads its current state from, and what the format bar reflects.
        public CaretStyle? StyleSource => content?.StyleSource;

        public bool? SelectionAll(Func<StyleSpan, bool> test) => content?.SelectionAll(test);

        internal SelectionMix Mix() => content?.Mix() ?? SelectionMix.None;

        // The selection's two ends as they stand, in no order; false with nothing selected.
        internal bool SelectionEnds(out CaretSlot anchor, out CaretSlot caret)
        {
            anchor = content?.AnchorSlot ?? default;
            caret = content?.CaretSlot ?? default;
            return content?.HasSelection == true;
        }

        // whether the note can be changed, and whether it holds more than plain characters
        internal bool IsWritable => Writable;
        internal bool TakesStyles => content != null && !Source && Kind != FileKind.PlainText;

        // where the caret or the selection is
        internal bool IsInTable => content?.caretBlock?.parent is StackPanelControl { parent: TableControl };
        internal bool IsOutsideTable => content?.caretBlock is BlockControl block && block.parent == content;
        internal bool HasPictureSelected => content?.SelectedPicture(out _, out _) == true;

        public TextStyleType CaretBlockStyling => content?.CaretBlockStyling ?? TextStyleType.Text;

        public void ApplyStyle(StyleDelta delta)
        {
            if (!Writable) return;

            using (BeginStep("Formatting"))
                if (content.ApplyStyle(delta)) MarkDirty();
            WarnLostFont(delta);
        }

        // Nothing is written, so there is no step and no dirty note until the next character.
        public void ArmStyle(StyleDelta delta)
        {
            content?.ArmStyle(delta);
            WarnLostFont(delta);
        }

        public void DisarmStyle() => content?.DisarmStyle();

        // For a control that must take the active context before it can be used: it captures the
        // range on the way in and hands it back here, rather than asking what is selected once the
        // note no longer holds the caret.
        public bool SelectedRange(out DocumentAddress from, out DocumentAddress to)
        {
            from = to = default;
            return content != null && content.OrderedSelection(out from, out to);
        }

        public void ApplyStyleTo(DocumentAddress from, DocumentAddress to, StyleDelta delta)
        {
            if (!Writable) return;

            using (BeginStep("Formatting"))
                if (content.ApplyStyleTo(from, to, delta)) MarkDirty();
            WarnLostFont(delta);
        }

        // a Markdown file, which keeps less than a note can show
        internal bool IsMarkdown => Kind == FileKind.Markdown && !Source;

        private void WarnLostFont(StyleDelta delta)
        {
            if (delta.fontSize.HasValue || delta.fontName != null || delta.variant != null) WarnLost("fonts and sizes");
        }

        // Says once per open Markdown file that a change just made will not be saved.
        private void WarnLost(string what)
        {
            if (!IsMarkdown || session.warnedLost || ConfirmWindow.isOpen || UIEngine.WindowOf(this) is not RenderWindow window) return;

            session.warnedLost = true;
            ConfirmWindow.Ask(window, $"A Markdown file cannot keep {what}. This change will not be saved.", null, ("OK", _ => { }));
        }

        public void SetBlockStyling(TextStyleType type)
        {
            if (!Writable) return;

            using (BeginStep("Paragraph style"))
                if (content.SetBlockStyling(type)) MarkDirty();
        }

        public TextAlignment CaretBlockAlignment => content?.CaretBlockAlignment ?? TextAlignment.Left;

        // Plain text has no paragraphs to align.
        public bool CanAlign => content != null && !Source && Kind != FileKind.PlainText;

        public void SetAlignment(TextAlignment alignment)
        {
            if (!CanAlign || !Writable) return;

            using (BeginStep("Alignment"))
                if (content.SetBlockAlignment(alignment)) MarkDirty();
            if (alignment != TextAlignment.Left) WarnLost("alignment");
        }

        internal bool SelectedParagraphs(out int first, out int last)
        {
            first = last = -1;
            return content != null && content.SelectedParagraphs(out first, out last);
        }

        // Changes the spacing or indents of a run of paragraphs as one step.
        internal void ChangeParagraphs(int first, int last, Action<NoteBlock> change)
        {
            if (!CanAlign || !Writable) return;

            using (BeginStep("Paragraph"))
                if (content.ChangeParagraphs(first, last, change)) MarkDirty();
            WarnLost("paragraph spacing and indents");
        }

        public void ToggleBullets(ListMarker marker = ListMarker.Disc)
        {
            if (!Writable) return;

            using (BeginStep("Bulleted list"))
                if (content.ToggleList(ListKind.Bullet, marker == ListMarker.Disc ? null : marker)) MarkDirty();
        }

        public void ToggleNumbers(ListMarker marker = ListMarker.Decimal)
        {
            if (!Writable) return;

            using (BeginStep("Numbered list"))
                if (content.ToggleList(ListKind.Bullet, marker)) MarkDirty();
        }

        public void ToggleTasks()
        {
            if (!Writable) return;

            using (BeginStep("Task list"))
                if (content.ToggleList(ListKind.Task, null)) MarkDirty();
        }

        public void ToggleSortedTasks()
        {
            if (!Writable) return;

            using (BeginStep("Sorted task list"))
                if (content.ToggleList(ListKind.SortedTask, null)) MarkDirty();
            if (content.caretBlock?.listKind == ListKind.SortedTask) WarnLost("a checklist that sorts itself");
        }

        // Re-sorts the sorted checklist under the caret by the current setting.
        public void SortCaretChecklist()
        {
            if (!Writable || content.caretBlock == null) return;

            using (BeginStep("Sort checklist"))
                if (content.SortChecklistAt(content.Blocks().IndexOf(content.caretBlock))) MarkDirty();
        }

        public void InsertRule()
        {
            if (!Writable) return;

            using (BeginStep("Horizontal line"))
                if (content.InsertRule()) MarkDirty();
            RequestScrollToCaret();
        }

        // Puts the caret at the start of the first heading reading as the text, and scrolls to it.
        public bool ShowHeading(string heading)
        {
            if (content == null) return false;
            ShowNote();

            string wanted = heading.Trim();
            List<BlockControl> blocks = content.Blocks();
            for (int i = 0; i < blocks.Count; i++)
            {
                BlockControl block = blocks[i];
                if (!NoteHeadings.IsHeading(block.stylingType)
                    || !string.Equals(block.text.Trim(), wanted, StringComparison.OrdinalIgnoreCase)) continue;

                content.SetCaret(block, 0);
                RequestScrollToCaret();
                return true;
            }
            return false;
        }

        // the note's kind, and the path it was worked out from
        private FileKind? kind;
        private string? kindPath;

        private FileKind? Kind
        {
            get
            {
                string? path = session?.path;
                if (ReferenceEquals(path, kindPath)) return kind;

                kindPath = path;
                kind = FileTypes.KindOf(path);
                return kind;
            }
        }

        // shown as code lines: a .tex file, or any file opened as its source
        private bool Source => activeDocument?.sourceLanguage != null || Kind == FileKind.Tex;

        public void SetChecked(BlockControl block, bool value)
        {
            if (ReferenceEquals(leaving, block.note)) leaving = null;
            else FinishLeaving();

            int index = content?.Blocks().IndexOf(block) ?? -1;
            if (index < 0 || !Writable) return;

            NoteNode[] nodes = activeDocument.blocks;
            int node = IsList && NoteList.IsTask(block.note) ? Array.IndexOf(nodes, block.note) : -1;
            bool isTop = node >= 0 && !NoteList.IsSubTask(nodes, node);
            int archive = isTop ? NoteList.ArchiveAt(nodes) : -1;
            bool isArchived = archive >= 0 && node > archive && node < NoteList.ArchiveEnd(nodes, archive);
            bool isSealed = block.note.seal != null || archive >= 0 && nodes[archive].seal != null;
            bool isLeaving = value && isTop && !isArchived && !isSealed && activeDocument.list.archiveTime == ArchiveTime.Ticked;
            DateTime? done = value && node >= 0 ? NoteList.Stamp() : null;

            using (BeginStep("Check"))
                if (isArchived && !value && !isSealed) NoteList.Restore(activeDocument, session?.undo, block.note);
                else if (block.listKind == ListKind.SortedTask && !isLeaving) content.SetCheckedSorted(index, value, done);
                else content.SetBlockList(index, b =>
                {
                    b.isChecked = value;
                    b.done = done;
                });
            MarkDirty();

            if (listView != null)
            {
                if (!isLeaving) return;
                using (BeginStep("Check", true)) NoteList.Archive(activeDocument, session?.undo, new List<NoteBlock>(1) { block.note });
                MarkDirty();
                return;
            }
            if (isLeaving) leaving = block.note;
            if (value && node >= 0 && block.listKind != ListKind.SortedTask || isLeaving) content.Strike(block, isLeaving ? FinishLeaving : null);
        }

        #region ---- list ----
        // a ticked task on its way to the archive, and the day the note was last swept on
        private NoteBlock? leaving;
        private DateTime sweptDay;

        public bool IsList => activeDocument?.list.isList == true && !Source;

        // Moves the task that has slid out to the archive, in the step that ticked it.
        private void FinishLeaving()
        {
            if (leaving is not NoteBlock task) return;

            leaving = null;
            if (!Writable || !IsList || !task.isChecked || Array.IndexOf(activeDocument.blocks, task) < 0) return;

            using (BeginStep("Check", true))
                content.SlideThrough(() => NoteList.Archive(activeDocument, session?.undo, new List<NoteBlock>(1) { task }));
            MarkDirty();
        }

        // Makes the note a list, or a plain note again with its text as it is.
        public void SetListMark(bool isList)
        {
            if (!Writable || Source || Kind is not (FileKind.Note or FileKind.Markdown) || activeDocument.list.isList == isList) return;

            leaving = null;
            using (BeginStep("List")) NoteList.SetMark(activeDocument, session?.undo, isList, IsMarkdown);
            MarkDirty();
        }

        // Changes the list's settings; turning to an archive that takes tasks when ticked takes those ticked already.
        public void SetList(NoteListSettings list)
        {
            if (!Writable || !IsList || list == activeDocument.list) return;

            using (BeginStep("List setting"))
            {
                NoteList.SetSettings(activeDocument, session?.undo, list, IsMarkdown);
                if (list.archiveTime == ArchiveTime.Ticked) NoteList.Sweep(activeDocument, session?.undo);
            }
            MarkDirty();
        }

        // Ticks a task done now, or unticks it, in a view of the list.
        internal void SetDone(NoteBlock task, bool value)
        {
            if (content?.Blocks().Find(block => ReferenceEquals(block.note, task)) is BlockControl line) SetChecked(line, value);
            tasks?.Read();
        }

        // Moves a task and what is nested under it before another, or last under a heading.
        internal void MoveTask(NoteBlock task, NoteBlock? heading, NoteBlock? before) =>
            EditTasks("Move task", () => NoteList.Move(activeDocument, session?.undo, task, heading, before));

        internal void AddTask(NoteBlock? heading, string name, TimeRange time) =>
            EditTasks("Add task", () => NoteList.Add(activeDocument, session?.undo, heading, name, time));

        internal void DeleteTask(NoteBlock task) => EditTasks("Delete task", () =>
        {
            NoteList.Delete(activeDocument, session?.undo, task);
            return true;
        });

        // Changes a task's name and time, and moves it last under another heading when it is to go there.
        internal void ChangeTask(string label, NoteBlock task, string name, TimeRange time, bool isMoved = false, NoteBlock? heading = null) =>
            EditTasks(label, () =>
            {
                bool isChanged = name.Length > 0 && name != NoteList.NameOf(task) || time != task.time;
                if (isChanged) NoteList.Change(activeDocument, session?.undo, task, name, time);
                return isMoved && NoteList.Move(activeDocument, session?.undo, task, heading, null) || isChanged;
            });

        // One undo step made in a view of the list, which then shows what became of it.
        private void EditTasks(string label, Func<bool> change)
        {
            if (Writable && IsList)
            {
                FinishLeaving();
                bool isChanged;
                using (BeginStep(label)) isChanged = change();
                if (isChanged) MarkDirty();
            }
            tasks?.Read();
        }

        // Whether the caret is in a task of a list note.
        internal bool IsInTask => IsList && content?.caretBlock is BlockControl block && block.parent == content && NoteList.IsTask(block.note);

        // Opens the times of the caret's task under its line.
        public void OpenTaskTime()
        {
            if (!IsInTask) return;

            LayoutRect line = content.caretBlock.arrangedRect;
            TaskTimePopup.Open(content.caretBlock, new Vector2(content.caretBlock.TextOrigin.X, line.Bottom));
        }

        public void SetTaskTime(BlockControl block, TimeRange time)
        {
            int index = content?.Blocks().IndexOf(block) ?? -1;
            if (index < 0 || !Writable || time == block.note.time) return;

            using (BeginStep("Deadline")) content.SetBlockList(index, b => b.time = time);
            MarkDirty();
        }

        // A list's chips change at a deadline's minute, and at midnight its done tasks move to the archive.
        public override void OnTick()
        {
            base.OnTick();
            if (!IsList || content == null) return;

            tasks?.SetAccent(Accent);
            DateTime now = NoteList.clock();
            if (now.Date != sweptDay)
            {
                bool isOpening = sweptDay == default;
                sweptDay = now.Date;
                content.TasksChanged();
                if (!isOpening && session != null)
                    using (BeginStep("Archive"))
                        if (NoteList.Sweep(activeDocument, session.undo)) MarkDirty();
            }
            else if (now >= content.nextChange) content.TasksChanged();

            DateTime next = content.nextChange < now.Date.AddDays(1) ? content.nextChange : now.Date.AddDays(1);
            if (next > now) WorkScheduler.RequestFrameAt(Engine.totalTime + (next - now).TotalSeconds);
        }
        #endregion

        // Positive nests, negative un-nests.
        public void ShiftListLevel(int delta)
        {
            if (content == null) return;

            if (content.caretBlock?.parent?.parent is TableControl table
                && !(content.AtListItemStart && (delta > 0 || content.caretBlock.listLevel > 0)))
            {
                BlockControl? next = table.StepCell(content.caretBlock, delta);
                if (next != null) content.SetCaret(next, 0);
                else if (delta > 0 && Writable)
                    using (BeginStep("Insert row"))
                        if (content.InsertTableRow(true, true)) MarkDirty();
                RequestScrollToCaret();
                return;
            }
            if (!Writable) return;

            using (BeginStep(delta > 0 ? "Indent" : "Outdent"))
                if (content.ShiftCodeIndent(delta) || content.ShiftListLevel(delta)) MarkDirty();
        }

        public void SetListMarker(ListMarker marker)
        {
            if (!Writable) return;

            using (BeginStep("List marker"))
                if (content.SetListMarker(marker)) MarkDirty();
        }

        public void ContinueNumbering()
        {
            if (!Writable) return;

            using (BeginStep("Continue numbering"))
                if (content.ContinueNumbering()) MarkDirty();
        }

        public void SetPictureWrap(PictureWrap wrap)
        {
            if (!Writable) return;

            using (BeginStep("Wrap picture"))
                if (content.SetPictureWrap(wrap)) MarkDirty();
        }

        public void SetPictureCollision(PictureCollision collision)
        {
            if (!Writable) return;

            using (BeginStep("Picture collision"))
                if (content.SetPictureCollision(collision)) MarkDirty();
        }

        // The selected picture's size, its file's own size and its turn in degrees, in pixels at 100% zoom.
        internal bool PictureLook(out Vector2 size, out Vector2 native, out float degrees)
        {
            size = native = default;
            degrees = 0f;
            return content != null && content.PictureLook(out size, out native, out degrees);
        }

        internal void SetPictureSize(Vector2 size, bool keepsProportions = false)
        {
            if (Writable && content.SetPictureSize(size, keepsProportions)) MarkDirty();
        }

        internal void SetPictureRotation(float degrees)
        {
            if (Writable && content.SetPictureRotation(degrees)) MarkDirty();
        }

        // Places an empty formula at the caret and opens its source.
        public void InsertFormula(bool display)
        {
            if (!Writable || content == null) return;

            DocumentAddress? at = content.PlaceMath(display);
            if (at == null)
            {
                Log.Info($"a formula cannot go in a plain text note, a code block or a rule; insert refused.");
                return;
            }
            FormulaPopup.Open(this, content, at.Value, true);
        }

        // A 3x3 table after the caret's block, its columns splitting the text width evenly.
        public void InsertTable()
        {
            if (!Writable) return;
            if (Source || Kind is FileKind.Markdown or FileKind.PlainText)
            {
                Log.Info($"a {Kind} note cannot store a table; insert refused.");
                return;
            }

            PageLayout page = Page!;
            float text = page.SizePx().X - (page.marginLeft + page.marginRight) * PageLayout.PxPerMm;
            using (BeginStep("Insert table"))
            {
                if (content.InsertTable(3, 3, MathF.Floor(text / 3f))) MarkDirty();
                else Log.Info($"a table cannot go inside another table; insert refused.");
            }
            RequestScrollToCaret();
        }

        // A table of contents after the caret's block.
        public void InsertToc()
        {
            if (!Writable) return;
            if (Source || Kind is FileKind.Markdown or FileKind.PlainText)
            {
                Log.Info($"a {Kind} note cannot store a table of contents; insert refused.");
                return;
            }
            if (content.caretBlock is not BlockControl block || block.parent != content)
            {
                Log.Info($"a table of contents cannot go inside a table; insert refused.");
                return;
            }

            PutNodes("Insert table of contents", Array.IndexOf(activeDocument.blocks, block.note) + 1, [], [new NoteToc()]);
        }

        public void DeleteToc(NoteToc toc)
        {
            int index = Writable ? Array.IndexOf(activeDocument.blocks, toc) : -1;
            if (index >= 0) PutNodes("Delete table of contents", index, [toc], []);
        }

        private void PutNodes(string label, int index, NoteNode[] before, NoteNode[] after)
        {
            NoteHeader header = NoteHeader.Of(activeDocument);
            NodesEdit edit = new NodesEdit(activeDocument, index, before, after, header, header);
            using (BeginStep(label)) session?.undo.Push(edit);
            edit.Redo();
            MarkDirty();
        }

        // A row or column command on the caret's table; nothing outside one. lost names what of it Markdown drops.
        public void ChangeTable(string label, Func<DocumentControl, bool> change, string? lost = null)
        {
            if (!Writable) return;

            bool isChanged;
            using (BeginStep(label))
                if (isChanged = change(content)) MarkDirty();
            RequestScrollToCaret();
            if (isChanged && lost != null) WarnLost(lost);
        }

        // The width of the caret's table column in pixels at 100% zoom; 0 outside a table.
        internal float CaretColumnWidth => content?.CaretColumnWidth ?? 0f;

        internal void SetCaretColumnWidth(float width) => ChangeTable("Column width", d => d.SetCaretColumnWidth(width), "column widths");

        // Opens the selected formula's source; false when no formula is selected.
        public bool EditFormula()
        {
            if (!Writable || content == null || !content.SelectedMath(out BlockControl block, out int index)) return false;

            FormulaPopup.Open(this, content, content.AddressOf(block, index), false);
            return true;
        }

        // The note's page format.
        public PageLayout? Page => activeDocument?.layout.Page;

        public int? PageAt(int block, int offset) => content?.PageAt(content.ViewOf(activeDocument.blocks[block]), offset);

        public void SetPage(PageLayout page)
        {
            if (content == null) return;

            bool isNumbered = Page?.pageNumbers == true;
            using (BeginStep("Page"))
            {
                session?.undo.Push(new PageEdit(activeDocument, activeDocument.layout.page, page));
                activeDocument.SetPage(page);
            }
            MarkDirty();
            RequestScrollToCaret();
            if (page.pageNumbers != isNumbered) WarnLost("page numbers");
        }

        // The page the view shows, which a view-only pick can make differ from the note's.
        public PageLayout? ViewedPage => content?.page;

        // Shows the note at another page without changing the note.
        public void ViewPage(PageLayout page)
        {
            if (content == null) return;

            content.page = page;
            content.InvalidateLayout();
            RequestScrollToCaret();
        }

        // The note's own palette, or the app's when it names none. Not undoable.
        public void SetPalette(string? name)
        {
            if (activeDocument == null) return;

            activeDocument.SetPalette(name);
            MarkDirty();
        }

        // Points the editor at the note's palette and paints that palette's ground.
        private void ApplyPalette()
        {
            string? name = activeDocument.palette;
            bool known = name != null && Palettes.Names.Contains(name);
            if (name != null && !known) Log.Warn($"Note palette '{name}' is not defined; showing the app's.");

            paletteName = known ? name! : "";
            role = known ? PaletteRole.Ground : PaletteRole.Clear;
            alpha = known ? 1f : 0f;
        }

        // The note's layout values. Not undoable.
        public void SetLayout(DocumentLayout layout)
        {
            if (content == null) return;

            activeDocument.SetLayout(layout);
            MarkDirty();
        }

        // One frontmatter key of a Markdown note, removed when value is null. Not undoable.
        public void SetFrontmatterValue(string key, string? value)
        {
            if (activeDocument == null) return;

            activeDocument.SetFrontmatterValue(key, value);
            MarkDirty();
        }

        // Whether the note's text refuses changes. Not undoable.
        public void SetReadOnly(bool value)
        {
            if (content == null) return;

            activeDocument.SetReadOnly(value);
            MarkDirty();
        }

        // The document zoom setting, clamped; 1 is 100%.
        internal static float DocumentZoom =>
            Math.Clamp(SettingsRegistry.Get<UISettings>().documentZoom.percent, 25f, 400f) / 100f;

        public static void ZoomIn() => StepZoom(10f);

        public static void ZoomOut() => StepZoom(-10f);

        private static void StepZoom(float delta) => SetZoom(SettingsRegistry.Get<UISettings>().documentZoom.percent + delta);

        internal static void SetZoom(float percent)
        {
            SettingsRegistry.Get<UISettings>().documentZoom.percent = Math.Clamp(percent, 25f, 400f);
            SettingsRegistry.Apply();
        }

        [A_XSDActionDependency("Document.Rezoom", "Settings", "Re-lays every open note, sheet and planner at the document zoom")]
        public static void Rezoom()
        {
            foreach (RenderWindow window in Engine.windows.Values)
                if (window.ui?.uiRoot is Control root) Rezoom(root);
        }

        private static void Rezoom(Control control)
        {
            if (control is DocumentEditorControl editor)
            {
                if (editor.content == null) return;

                editor.content.zoom = editor.zoomOverride ?? DocumentZoom;
                editor.content.InvalidateLayout();
                editor.listView?.SetContentZoom(DocumentZoom);
                editor.RequestScrollToCaret();
                return;
            }
            if (control is SheetControl sheet)
            {
                sheet.SetZoom(DocumentZoom);
                return;
            }
            if (control is PlannerEditorControl planner)
            {
                planner.SetContentZoom(DocumentZoom);
                return;
            }

            foreach (Entity child in control.children)
                if (child is Control next) Rezoom(next);
        }
        #endregion

        #region ---- selection ----
        public void CollapseSelection() => content?.CollapseSelection();

        public void SelectAll() => content?.SelectAll();

        public bool DeleteSelection()
        {
            if (!Writable || !content.DeleteSelection()) return false;

            MarkDirty();
            return true;
        }

        public BlockControl CaretBlock => content?.caretBlock;

        // Puts the caret at a block and offset, and scrolls to it.
        public void GoTo(int block, int offset)
        {
            if (content == null) return;
            ShowNote();

            DocumentAddress at = new DocumentAddress(block, offset);
            content.Select(at, at);
            RequestScrollToCaret();
        }

        // Two clicks take the word, three the visual line.
        internal void SelectLine()
        {
            MoveCaret(CaretMove.LineStart);
            MoveCaret(CaretMove.LineEnd, true);
        }

        internal void BeginSelectionDrag() => StartDrag();

        // Held-button drag: the caret follows the pointer, the anchor stays where the press landed.
        public override void OnDrag(PointerEvent e)
        {
            base.OnDrag(e);
            if (content == null) return;

            AutoScroll(e.point);

            if (content.CaretOffText(e.point, out BlockControl block, out int offset))
                content.SetCaret(block, offset, true);
        }

        // Dragging past the viewport edge scrolls, so a selection can run off-screen. The caret
        // resolves against the geometry this frame still has and catches up on the next tick.
        private void AutoScroll(Vector2 point)
        {
            LayoutRect inner = arrangedRect.Shrink(arrange.padding);

            float overshoot = point.Y < inner.y ? point.Y - inner.y
                            : point.Y > inner.Bottom ? point.Y - inner.Bottom
                            : 0f;
            if (overshoot == 0f) return;

            Vector2 offset = GetScrollOffset();
            SetScrollOffset(new Vector2(offset.X, offset.Y + overshoot * autoScrollRate));
        }
        #endregion

        #region ---- caret movement ----
        public void MoveCaret(CaretMove move, bool extend = false)
        {
            if (content?.caretBlock == null) return;

            if (move == CaretMove.Left) MoveLeft(extend);
            else if (move == CaretMove.Right) MoveRight(extend);
            else if (move == CaretMove.WordLeft || move == CaretMove.WordRight) MoveWord(move == CaretMove.WordLeft ? -1 : 1, extend);
            else if (move == CaretMove.DocumentStart || move == CaretMove.DocumentEnd) MoveToEnd(move == CaretMove.DocumentEnd, extend);
            else MoveToPoint(move, extend);

            RequestScrollToCaret();
        }

        // At a block's edge a word move steps into the neighbour, like a character move does.
        private void MoveWord(int direction, bool extend)
        {
            BlockControl block = content.caretBlock;
            int offset = content.caretOffset;

            if (direction < 0 ? offset == 0 : offset == block.Length)
            {
                if (direction < 0) MoveLeft(extend);
                else MoveRight(extend);
                return;
            }

            content.SetCaret(block, TextInputActions.WordEdge(block.text ?? string.Empty, offset, direction), extend);
        }

        private void MoveToEnd(bool end, bool extend)
        {
            List<BlockControl> blocks = content.Blocks();
            if (blocks.Count == 0) return;

            if (end) content.SetCaret(blocks[^1], blocks[^1].Length, extend);
            else content.SetCaret(blocks[0], 0, extend);
        }

        private void MoveLeft(bool extend)
        {
            if (content.caretOffset > 0)
            {
                content.SetCaret(content.caretBlock, content.caretOffset - 1, extend);
                return;
            }

            BlockControl previous = content.AdjacentBlock(content.caretBlock, -1);
            if (previous != null) content.SetCaret(previous, previous.Length, extend);
        }

        private void MoveRight(bool extend)
        {
            if (content.caretOffset < content.caretBlock.Length)
            {
                content.SetCaret(content.caretBlock, content.caretOffset + 1, extend);
                return;
            }

            BlockControl next = content.AdjacentBlock(content.caretBlock, 1);
            if (next != null) content.SetCaret(next, 0, extend);
        }

        // Up/down, line start/end and page moves are all "resolve this point", because a visual line
        // is a line of the block rather than of the caret.
        private void MoveToPoint(CaretMove move, bool extend)
        {
            if (!content.CaretPoint(out float x, out float y, out float height)) return;

            LayoutRect inner = content.arrangedRect.Shrink(content.arrange.padding);
            float page = arrangedRect.Shrink(arrange.padding).height;

            float targetX = move switch
            {
                CaretMove.LineStart => inner.x,
                CaretMove.LineEnd => inner.x + inner.width,
                _ => x
            };

            float targetY = move switch
            {
                CaretMove.Up => y,
                CaretMove.Down => y + height,
                CaretMove.PageUp => y - page,
                CaretMove.PageDown => y + page,
                _ => y + height * 0.5f
            };

            // Up and down have to exclude the line the caret is already on. Probing just outside it
            // is not enough: blocks are spaced apart, so the current line stays the nearest band to a
            // point one pixel off it and the caret never crosses a block boundary.
            float bandMin = move == CaretMove.Down ? y + height : float.NegativeInfinity;
            float bandMax = move == CaretMove.Up ? y : float.PositiveInfinity;

            if (content.CaretAtPoint(targetX, targetY, out BlockControl block, out int offset, bandMin, bandMax))
                content.SetCaret(block, offset, extend);
        }
        #endregion

        #region ---- editing ----
        public void Backspace(bool word = false) => DeleteOver(word ? CaretMove.WordLeft : CaretMove.Left);

        public void Delete(bool word = false) => DeleteOver(word ? CaretMove.WordRight : CaretMove.Right);

        // Without a selection the caret makes one a character wide, so deleting past a block boundary
        // follows the same rules the arrow keys already resolve.
        private void DeleteOver(CaretMove move)
        {
            if (content?.caretBlock == null || !Writable) return;

            bool backward = move == CaretMove.Left || move == CaretMove.WordLeft;
            using (BeginStep(backward ? "Backspace" : "Delete", InputHandler.firingRepeat))
            {
                if (backward && content.ClearListAtCaret())
                {
                    MarkDirty();
                    return;
                }

                CaretSlot? start = content.HasSelection ? null : content.Focus;
                if (start != null) MoveCaret(move, true);
                if (content.DeleteSelection(start == null)) MarkDirty();
                else if (start is CaretSlot slot) content.SetCaret(slot.block, slot.offset);
            }

            RequestScrollToCaret();
        }

        public void SplitBlock()
        {
            if (!Writable) return;

            using (BeginStep("New paragraph"))
                content.SplitBlock();

            MarkDirty();
            RequestScrollToCaret();
        }

        // One character, recorded against the block it lands in.
        public void TypeChar(char c)
        {
            if (!Writable) return;

            content.TypeChar(c);
            LinkSuggest.Typed(content);
            RequestScrollToCaret();
        }
        #endregion

        #region ---- clipboard ----
        public bool Copy()
        {
            content?.CopySelection();
            return content != null;
        }

        public bool Cut()
        {
            if (content == null) return false;
            if (content.SelectedFragment() == null) return true;

            content.CopySelection();
            if (!Writable) return true;
            using (BeginStep("Cut"))
                content.DeleteSelection();

            MarkDirty();
            RequestScrollToCaret();
            return true;
        }

        public bool Paste(string text)
        {
            if (content == null) return false;
            if (!Writable) return true;

            bool pasted;
            using (BeginStep("Paste"))
                pasted = content.PasteText(text);

            if (pasted)
            {
                MarkDirty();
                RequestScrollToCaret();
            }
            return true;
        }

        // A live link to the copied sheet cells; false when the clipboard is not a sheet copy this note can take.
        public bool PasteLink()
        {
            if (content == null || !Writable) return false;
            string? text = ClipboardText.Get();
            if (string.IsNullOrEmpty(text)) return false;

            bool pasted;
            using (BeginStep("Paste link"))
                pasted = content.PasteLink(text);

            if (pasted)
            {
                MarkDirty();
                RequestScrollToCaret();
            }
            return pasted;
        }

        public void RenameSheetLinks(Func<string, string?> rename) => content?.RenameSheetLinks(rename);

        public void RenameNoteLinks(Func<string, string?> rename) => content?.RenameNoteLinks(rename);

        // Saves the picture beside the note under attachments/ and puts it in at the caret.
        public bool PasteImage(Image image)
        {
            string? folder = AttachmentsFolder("paste");
            if (folder == null) return content != null && session != null;

            string file = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(session!.path)} {DateTime.Now:yyyyMMdd-HHmmss}.png");
            image.SavePng(file);
            PutPicture(file, "Paste picture");
            return true;
        }

        // Copies a picture file beside the note under attachments/, unchanged, and puts it in at the caret.
        public bool InsertPictureFile(string source)
        {
            string? folder = AttachmentsFolder("insert");
            if (folder == null || !File.Exists(source)) return false;

            string file = Path.Combine(folder, Path.GetFileName(source));
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase))
            {
                string stem = Path.GetFileNameWithoutExtension(source), extension = Path.GetExtension(source);
                for (int n = 2; File.Exists(file); n++)
                    file = Path.Combine(folder, $"{stem} ({n}){extension}");
                VaultFiles.Copy(source, file);
            }
            return PutPicture(file, "Insert picture");
        }

        // The note's attachments folder, made if missing; null when the note cannot take a picture.
        private string? AttachmentsFolder(string verb)
        {
            if (content == null || session == null || !Writable) return null;
            if (Source || Kind == FileKind.PlainText)
            {
                Log.Info($"a plain text note cannot hold a picture; {verb} refused.");
                return null;
            }

            string folder = Path.Combine(Path.GetDirectoryName(session.path)!, "attachments");
            Directory.CreateDirectory(folder);
            return folder;
        }

        private bool PutPicture(string file, string label)
        {
            bool put;
            using (BeginStep(label))
                put = content.PasteImage(file);

            if (put)
            {
                MarkDirty();
                RequestScrollToCaret();
            }
            return put;
        }
        #endregion

        #region ---- text drop ----
        public override bool DraggingOverStart(Control dragged, Vector2 point) => DraggingOver(dragged, point);

        public override bool DraggingOver(Control dragged, Vector2 point)
        {
            DocumentControl source = DocumentControl.TextDragSource(dragged);
            if (!Writable || source == null || listView != null) return false;

            source.textDragHovered = true;
            AutoScroll(point);
            content.ShowDropAt(point);
            return true;
        }

        public override bool DraggingOverEnd(Control dragged)
        {
            if (DocumentControl.TextDragSource(dragged) != null) content?.HideDrop();
            return false;
        }

        // Takes a text drop from this note or another.
        public override bool FinishDrag(Control dragged, Vector2 point)
        {
            DocumentControl source = DocumentControl.TextDragSource(dragged);
            if (source == null || !Writable || listView != null) return false;

            content.HideDrop();
            if (!content.CaretOffText(point, out BlockControl block, out int offset)) return true;

            CaretSlot slot = new CaretSlot(block, offset);
            bool copy = InputHandler.instance.IsModifierDown(InputModifier.Copy);
            bool changed;

            if (ReferenceEquals(source, content))
            {
                using (BeginStep(copy ? "Copy" : "Move"))
                    changed = content.DropSelection(slot, copy);
                if (!changed) content.SetCaret(block, offset);
            }
            else
            {
                DocumentFragment fragment = source.SelectedFragment();
                if (fragment == null) return true;

                using (BeginStep("Drop"))
                    content.InsertAt(slot, fragment);
                changed = true;

                if (!copy && source.parent is DocumentEditorControl from)
                    using (from.BeginStep("Move"))
                        from.DeleteSelection();
            }

            if (changed) MarkDirty();
            FocusCaret();
            RequestScrollToCaret();
            return true;
        }
        #endregion

        public void FocusCaret()
        {
            if (content == null) return;

            if (listView != null)
            {
                UIEngine.SetActiveControl(listView);
                return;
            }
            UIEngine.SetActiveControl(this);
            content.FocusCaret();
        }

        #region ---- list views ----
        // the list as a board, a calendar or a Gantt chart in place of the page; null while the note itself shows
        public PlannerEditorControl? listView { get; private set; }
        private NoteTasks? tasks;
        private ViewSwitchControl? viewSwitch;

        // the accent the tasks of a list without a colour take
        private Vector3 Accent => Palettes.ColorOf(Palettes.Surface(palette ?? Palettes.Default, PaletteRole.Accent));

        // Shows a view of the list, or the note itself for null.
        public void ShowList(PlannerView? view)
        {
            if (content == null || view == listView?.view || view != null && !IsList) return;

            bool hadFocus = HasFocus();
            if (view is not PlannerView shown)
            {
                CloseList();
                if (pendingView != null) pendingView.listView = string.Empty;
            }
            else if (listView != null) listView.ShowView(shown);
            else
            {
                FinishLeaving();
                pendingView = ViewState();
                content.DisarmStyle();
                content.Blur();
                content.Hide();
                tasks = NoteTasks.Open(activeDocument, Accent);
                listView = new PlannerEditorControl(this, tasks, shown);
                AddOver(listView);
            }
            if (hadFocus) FocusCaret();
        }

        // Eases to a view of the list, or to the note itself for null.
        public void TurnTo(PlannerView? view)
        {
            viewSwitch?.Finish();
            if (content == null || view == listView?.view || view != null && !IsList) return;

            if (viewSwitch == null) viewSwitch = new ViewSwitchControl();
            else children.Remove(viewSwitch);
            NoteTasks moving = NoteTasks.Open(activeDocument, Accent);
            AddOver(viewSwitch);
            viewSwitch.Run(ShownTasks, moving.planner.ColorOf, () =>
            {
                ShowList(view);
                children.Remove(viewSwitch);
                AddOver(viewSwitch);
            }, moving.Close);
        }

        // Shows the note itself, for something in it to be scrolled to.
        private void ShowNote()
        {
            viewSwitch?.Finish();
            if (listView == null) return;

            ShowList(null);
            pendingView = null;
        }

        private void CloseList()
        {
            if (listView == null) return;

            listView.Destroy();
            listView = null;
            tasks?.Close();
            tasks = null;
            content?.Show();
            InvalidateLayout();
        }

        // A child over the content, as the scroll thumbs are.
        private void AddOver(Control over)
        {
            over.parent = this;
            children.Add(over);
            MarkTreeOrderDirty();
            InvalidateLayout();
        }

        // Where the tasks in view are, on the page or in the shown view.
        private void ShownTasks(List<ShownTask> into)
        {
            if (listView != null)
            {
                listView.ShownTasks(into);
                return;
            }

            List<BlockControl> lines = content.Blocks();
            for (int i = 0; i < lines.Count; i++)
                if (!lines[i].hidden && NoteList.IsTask(lines[i].note) && lines[i].arrangedRect.Overlaps(arrangedRect) && NoteTasks.TicketOf(lines[i].note) is PlannerTicket ticket)
                    into.Add(new ShownTask(ticket, lines[i].arrangedRect));
        }

        protected override Vector2 MeasureCore(Vector2 availableSize)
        {
            viewSwitch?.Measure(availableSize);
            if (listView == null) return base.MeasureCore(availableSize);

            listView.Measure(availableSize);
            arrange.desired = availableSize;
            SetFlag(ArrangeFlags.MeasureDirty, false);
            return arrange.desired;
        }

        private void ArrangeList(LayoutRect finalRect)
        {
            WriteArranged(finalRect);
            listView!.Arrange(finalRect);
            for (int i = 0; i < children.Count; i++)
                if (children[i] is ScrollThumbControl thumb) thumb.Arrange(LayoutRect.Empty);
            SetFlag(ArrangeFlags.ArrangeDirty, false);
        }

        public override bool OnPointerScroll(PointerEvent e) => listView == null && base.OnPointerScroll(e);
        #endregion

        // The scroll every editing path asks for happens here, because this is the first moment the
        // caret's block has the layout it now lives in.
        //
        // Both branches after ScrollIntoView are load-bearing, and this method must never exit with
        // the arrange flag set. InvalidateArrange bails the moment it meets a control already dirty
        // — and from in here every ancestor is still mid-Arrange — so a flag left set makes the
        // editor permanently dirty and every later invalidate from it is silently dropped.
        protected override void ArrangeCore(LayoutRect finalRect)
        {
            if (listView != null) ArrangeList(finalRect);
            else base.ArrangeCore(finalRect);
            viewSwitch?.Arrange(finalRect);
            if (listView != null) return;

            if (pendingView != null && content != null)
            {
                SessionTab view = pendingView;
                pendingView = null;

                if (ScrollToView(view)) base.ArrangeCore(finalRect);
                else SetFlag(ArrangeFlags.ArrangeDirty, false);
                return;
            }

            if (!scrollToCaretPending || content == null) return;
            scrollToCaretPending = false;

            if (!content.CaretPoint(out float x, out float y, out float height)) return;

            LayoutRect caretRect = new LayoutRect(x, y, CaretControl.Width, height);
            bool tableMoved = false;
            if (DocumentControl.TableViewport(content.caretBlock) is ScrollableControl viewport)
            {
                Vector2 tableBefore = viewport.GetScrollOffset();
                viewport.ScrollIntoView(caretRect);
                tableMoved = viewport.GetScrollOffset() != tableBefore;
            }

            Vector2 before = GetScrollOffset();
            ScrollIntoView(caretRect);

            if (GetScrollOffset() != before || tableMoved)
            {
                Profiling.Zone.Start("Editor.Rearrange");
                base.ArrangeCore(finalRect);
                Profiling.Zone.End("Editor.Rearrange");
            }
            else SetFlag(ArrangeFlags.ArrangeDirty, false);
        }

        // Deferred to the next Arrange, never done here: a block created this tick has no arranged
        // rect yet, and ScrollIntoView reads a zero rect as "above the viewport" and jumps to the
        // top of the note.
        internal void RequestScrollToCaret()
        {
            if (listView != null) return;

            scrollToCaretPending = true;
            InvalidateArrange();
        }

        // Where the reader was: caret, selection, the line at the top of the view, the header.
        public SessionTab ViewState()
        {
            if (pendingView != null)
            {
                listView?.SaveTo(pendingView);
                return pendingView;
            }

            SessionTab view = new SessionTab();
            if (content == null) return view;

            if (content.caretBlock != null)
            {
                DocumentAddress caret = content.AddressOf(content.caretBlock, content.caretOffset);
                DocumentAddress anchor = content.AnchorAddress;
                (view.caretBlock, view.caretOffset) = (caret.block, caret.offset);
                (view.anchorBlock, view.anchorOffset) = (anchor.block, anchor.offset);
            }

            LayoutRect inner = arrangedRect.Shrink(arrange.padding);
            if (content.CaretAtPoint(inner.x, inner.y, out BlockControl top, out int topOffset))
            {
                DocumentAddress at = content.AddressOf(top, topOffset);
                (view.topBlock, view.topOffset) = (at.block, at.offset);
                view.topDelta = inner.y - (top.TextOrigin.Y + top.CaretAt(topOffset).top);
            }

            view.scrollX = GetScrollOffset().X;
            view.propertiesOpen = content.header is ExpanderControl { expanded: true };
            if (Kind == FileKind.Markdown)
            {
                List<NoteBlock> blocks = content.document.Blocks();
                StringBuilder folded = new StringBuilder();
                for (int i = 0; i < blocks.Count; i++)
                    if (blocks[i].folded) folded.Append(folded.Length > 0 ? "," : "").Append(i);
                view.folded = folded.ToString();
            }
            return view;
        }

        // Puts a ViewState back; the scroll waits for the first Arrange that has lines to measure from.
        public void RestoreView(SessionTab view)
        {
            if (content == null) return;

            content.Select(new DocumentAddress(view.anchorBlock, view.anchorOffset),
                           new DocumentAddress(view.caretBlock, view.caretOffset));
            if (content.header is ExpanderControl expander) expander.expanded = view.propertiesOpen;
            if (Kind == FileKind.Markdown && view.folded.Length > 0)
            {
                List<NoteBlock> blocks = content.document.Blocks();
                foreach (string index in view.folded.Split(','))
                    if (int.TryParse(index, out int i) && i >= 0 && i < blocks.Count) blocks[i].folded = true;
                content.FoldsChanged();
            }

            pendingView = view;
            InvalidateArrange();
            if (!IsList || !Enum.TryParse(view.listView, out PlannerView shown) || !Enum.IsDefined(shown)) return;

            ShowList(shown);
            listView!.RestoreFrom(view);
        }

        private bool ScrollToView(SessionTab view)
        {
            Vector2 before = GetScrollOffset();
            float y = before.Y;

            if (content.Resolve(new DocumentAddress(view.topBlock, view.topOffset), out BlockControl block, out int offset))
            {
                float lineTop = block.TextOrigin.Y + block.CaretAt(offset).top;
                y += lineTop - arrangedRect.Shrink(arrange.padding).y + view.topDelta;
            }

            SetScrollOffset(new Vector2(view.scrollX, y));
            return GetScrollOffset() != before;
        }

        // The gutter and the editor's own padding, which the content does not cover.
        public override bool OnPointerPress(PointerEvent e)
        {
            if (content == null || listView != null) return false;

            content.DisarmStyle();
            if (content.CaretOffText(e.point, out BlockControl block, out int offset))
                content.SetCaret(block, offset, DocumentControl.Extending);

            return true;
        }

        #region ---- focus ----
        public void OnContextAdded(string context)
        {
            if (context != "ActiveControl" || listView != null) return;

            content?.FocusCaret();
            if (session != null && content != null) session.lead = content;
        }

        // Raised only when the context went somewhere outside the editor.
        public void OnContextRemoved(string context)
        {
            if (context != "ActiveControl") return;

            for (Control control = UIEngine.activeControl; control != null; control = control.parent as Control)
                if (ReferenceEquals(control, this)) return;

            content?.Blur();
        }
        #endregion
    }
}
