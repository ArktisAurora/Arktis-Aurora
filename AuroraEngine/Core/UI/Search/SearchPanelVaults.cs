using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Editing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.Threading;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Windows;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;

namespace ArctisAurora.Core.UI.Search
{
    // Where the panel looks.
    public enum SearchScope
    {
        Document, Vault, Vaults
    }

    // One of the scopes over the query.
    public readonly struct SearchScopeItem : IListItem
    {
        public readonly SearchScope which;
        public readonly bool isOn;

        public object Key => which;
        public string text => which == SearchScope.Document ? "This document" : which == SearchScope.Vault ? "This vault" : "All open vaults";

        public SearchScopeItem(SearchScope which, bool isOn)
        {
            this.which = which;
            this.isOn = isOn;
        }
    }

    // A line under the count: a vault still being indexed, one that is not searched, or what a replace left alone.
    public readonly struct SearchNotice : IListItem
    {
        public readonly string text;
        public readonly bool isProgress;
        public readonly bool isLocked;
        public readonly float done;
        public readonly float left;

        private readonly string key;
        public object Key => key;

        public SearchNotice(string key, string text, bool isLocked = false, bool isProgress = false, float done = 0f, float left = 0f)
        {
            this.key = key;
            this.text = text;
            this.isLocked = isLocked;
            this.isProgress = isProgress;
            this.done = done;
            this.left = left;
        }
    }

    // The panel over a vault, or every open one.
    public sealed partial class SearchPanelControl
    {
        private const int scopeCount = 3;

        // the least time between two searches for what changed in the vaults, in seconds
        private const double againAfter = 0.5;

        // files left to index from which on the panel says so
        private const int mostUnsaid = 50;

        private static readonly SearchVault[] noVaults = Array.Empty<SearchVault>();

        // set by the host: the open vaults, and what shows a file or a folder
        public static Func<SearchVault[]>? openVaults;
        public static Action<string, bool>? openHit;

        private readonly SearchScopeItem[] scopeItems = new SearchScopeItem[scopeCount];
        private SearchScope scope;

        // the open vaults as they were last told of
        private SearchVault[] known = noVaults;
        private int knownRevision = -1;

        // what is searched, what was found in it and the row picked
        private readonly VaultScan vaultScan = new VaultScan();
        private SearchVault[] searched = noVaults;
        private VaultResult? vaultResult;
        private int vaultPicked;
        private bool isPickedByHand;
        private int askedRevision;
        private bool isStale;
        private double askedAt;

        // the hit whose document is being opened, and whether the focus goes there
        private VaultHit? wanted;
        private bool isFocusWanted;

        // what a replace has to say over the notices
        private SearchNotice? leftAlone;

        private bool isInVaults => scope != SearchScope.Document;

        private bool hasVaultHits => vaultResult is { hits.Length: > 0 };

        #region ---- scope ----
        internal void SetScope(SearchScope which)
        {
            if (scope == which) return;

            scope = which;
            queryBox.hint = which == SearchScope.Document ? "Find in this document" : which == SearchScope.Vault ? "Find in this vault" : "Find in all open vaults";
            said = null;
            leftAlone = null;
            wanted = null;
            FillScopes();
            if (isInVaults)
            {
                vaultResult = null;
                vaultPicked = 0;
                isPickedByHand = false;
                hits.Show(null);
                AskVaults();
            }
            else
            {
                vaultScan.Ask();
                vaultResult = null;
                FillNotices();
            }
            Ask();
        }

        private void FillScopes()
        {
            for (int i = 0; i < scopeItems.Length; i++) scopeItems[i] = new SearchScopeItem((SearchScope)i, (SearchScope)i == scope);
            scopes.Fill<SearchScopeItem>(scopeItems);
        }

        // The vaults the scope stands for: the one the focused document is in, or the first when it is in none.
        private SearchVault[] InScope()
        {
            if (knownRevision != VaultIndex.Revision)
            {
                known = openVaults?.Invoke() ?? noVaults;
                knownRevision = VaultIndex.Revision;
            }
            SearchVault[] open = known;
            if (scope == SearchScope.Vaults || open.Length == 0) return open;

            int best = 0;
            int longest = -1;
            for (int i = 0; targetPath != null && i < open.Length; i++)
                if (open[i].root.Length > longest && targetPath.StartsWith(open[i].root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    best = i;
                    longest = open[i].root.Length;
                }
            return new SearchVault[] { open[best] };
        }
        #endregion

        #region ---- finding in vaults ----
        // Looks again once an index or the focused document changed.
        private void FollowVaults()
        {
            if (!isInVaults) return;

            isStale |= askedRevision != VaultIndex.Revision;
            if (!isStale) return;
            if (Engine.totalTime - askedAt < againAfter)
            {
                WorkScheduler.RequestFrameAt(askedAt + againAfter);
                return;
            }
            AskVaults();
        }

        private void AskVaults()
        {
            if (!isInVaults) return;

            int run = vaultScan.Ask();
            isStale = false;
            askedAt = Engine.totalTime;
            askedRevision = VaultIndex.Revision;
            searched = InScope();
            FillNotices();
            if (searched.Length == 0 || query.IsTooShort || query.problem != null)
            {
                FoundInVaults(null);
                return;
            }

            SearchVault[] vaults = searched;
            OpenText[] open = OpenTexts();
            TextQuery asked = query;
            Task.Run(() => vaultScan.Run(run, asked, vaults, open, found => Engine.Post(() =>
            {
                if (!destroyed && isInVaults && vaultScan.IsNewest(run)) FoundInVaults(found);
            })));
        }

        // The text of every document a tab shows.
        private static OpenText[] OpenTexts()
        {
            List<OpenText> texts = new List<OpenText>(16);
            foreach (RenderWindow window in Engine.windows.Values)
                if (WorkspaceControl.In(window.ui?.uiRoot!) is WorkspaceControl shown) AddTexts(shown, texts);
            return texts.ToArray();
        }

        private static void AddTexts(Control from, List<OpenText> texts)
        {
            List<Entity> parts = from.children;
            for (int i = 0; i < parts.Count; i++)
                if (parts[i] is TabItemControl item)
                {
                    if (TabViewControl.FileEditorOf(item) is IFileEditor { path: string path, findable: IFindable document })
                        texts.Add(new OpenText(path, (FindPiece[])document.Pieces().Clone()));
                }
                else if (parts[i] is Control part) AddTexts(part, texts);
        }

        private void FoundInVaults(VaultResult? found)
        {
            VaultHit? kept = isPickedByHand && hasVaultHits ? vaultResult!.hits[vaultPicked] : null;
            vaultResult = found;
            vaultPicked = 0;
            if (kept is VaultHit before && found != null)
                for (int i = 0; i < found.hits.Length; i++)
                    if (found.hits[i].IsSameAs(in before))
                    {
                        vaultPicked = i;
                        break;
                    }

            hits.Show(found == null ? null : new VaultRows(found));
            hits.Pick(vaultPicked);
            Report();
        }

        private string ReportVaults()
        {
            if (searched.Length == 0) return "Open a vault to search it";
            if (query.IsEmpty) return "Type to find";
            if (query.IsTooShort) return $"Type {TextQuery.shortest} letters or more";
            if (vaultResult == null || vaultResult.total == 0) return vaultResult is { isFinal: true } ? "No results" : "Searching...";

            string text = $"{vaultResult.total:N0} {(vaultResult.total == 1 ? "result" : "results")} in {vaultResult.fileCount:N0} {(vaultResult.fileCount == 1 ? "place" : "places")}";
            return vaultResult.total > vaultResult.hits.Length ? text + $", the closest {vaultResult.hits.Length:N0} listed" : text;
        }

        private void FillNotices()
        {
            List<SearchNotice> lines = new List<SearchNotice>(4);
            if (leftAlone is SearchNotice alone) lines.Add(alone);
            for (int i = 0; isInVaults && i < searched.Length; i++)
            {
                ref readonly SearchVault vault = ref searched[i];
                if (vault.index is not VaultIndex index)
                {
                    lines.Add(new SearchNotice(vault.root, vault.isLocked ? $"{vault.name} is locked, so nothing in it is searched" : $"{vault.name} is encrypted, so nothing in it is searched", true));
                    continue;
                }
                int done = index.done;
                int total = index.total;
                if (total - done >= mostUnsaid)
                    lines.Add(new SearchNotice(vault.root, $"{vault.name}: indexing {done:N0} of {total:N0} files, searching what is done", false, true, Math.Max(done, 1), total - done));
            }
            if (lines.Count == 0) notices.Hide();
            else
            {
                notices.Fill<SearchNotice>(lines.ToArray());
                notices.Show();
            }
        }
        #endregion

        #region ---- opening hits ----
        private void StepInVaults(int by)
        {
            if (!hasVaultHits) return;

            vaultPicked = (vaultPicked + by + vaultResult!.hits.Length) % vaultResult.hits.Length;
            isPickedByHand = true;
            hits.Pick(vaultPicked);
            hits.ScrollToPicked();
            said = null;
            Report();
        }

        // Opens the file of a hit there; one found by its name at its start, a folder in the sidebar.
        private void OpenHit(int index, bool isFocused)
        {
            if (!hasVaultHits) return;

            VaultHit hit = vaultResult!.hits[index];
            vaultPicked = index;
            isPickedByHand = true;
            hits.Pick(index);
            hits.ScrollToPicked();
            wanted = hit.isPathName ? null : hit;
            isFocusWanted = isFocused;
            openHit?.Invoke(hit.path, hit.isFolder);
            GoToWanted();
        }

        // Shows the hit that was opened once its document was looked through.
        private void GoToWanted()
        {
            if (wanted is not VaultHit hit || !hasHits || !ReferenceEquals(result!.query, query) || !string.Equals(targetPath, hit.path, StringComparison.OrdinalIgnoreCase)) return;

            wanted = null;
            int index = hit.IndexIn(result);
            if (index < 0) return;

            picked = index;
            target!.Mark(result, index);
            target.Show(result, index);
            if (isFocusWanted) target.TakeFocus();
        }
        #endregion

        #region ---- replacing in vaults ----
        private void ReplaceInVaults(bool isAll)
        {
            if (!hasVaultHits) return;
            if (FileReplace.isRunning)
            {
                SayInVaults("Still replacing");
                return;
            }
            if (isAll)
            {
                if (!vaultResult!.isFinal || IsIndexing())
                {
                    SayInVaults("Wait until everything is searched");
                    return;
                }
                FileReplace.Start(vaultResult.query, replacement, vaultResult.replaceable, null, ReplacedInVaults);
                return;
            }

            VaultHit hit = vaultResult!.hits[vaultPicked];
            if (hit.isPathName || hit.part is FindPart.Name or FindPart.Result)
            {
                StepInVaults(1);
                SayInVaults(hit.part == FindPart.Result ? "A formula's result is not replaced" : "A name is not replaced");
                return;
            }
            if (hasVaultHits && vaultPicked + 1 < vaultResult.hits.Length) StepInVaults(1);
            FileReplace.Start(vaultResult.query, replacement, new string[] { hit.path }, hit, ReplacedInVaults);
        }

        private bool IsIndexing()
        {
            for (int i = 0; i < searched.Length; i++)
                if (searched[i].index is { isCurrent: false } index && index.total != index.done) return true;
            return false;
        }

        private void ReplacedInVaults(FileReplace replace)
        {
            if (destroyed) return;

            leftAlone = null;
            string names = Names(replace.failed);
            if (names.Length > 0) leftAlone = new SearchNotice("left", "Could not be changed: " + names);
            else if (replace.leftIn.Count > 0) leftAlone = new SearchNotice("left", "Left as they were: names and results in " + Names(replace.leftIn));
            AskVaults();
            isStale = true;
            SayInVaults(replace.replaced == 0 ? "Nothing was replaced"
                : $"Replaced {replace.replaced:N0} in {replace.fileCount:N0} {(replace.fileCount == 1 ? "file" : "files")}" + (replace.left > 0 ? $", {replace.left:N0} left as they were" : ""));
        }

        private void SayInVaults(string text)
        {
            said = text;
            Report();
        }

        private static string Names(List<string> of)
        {
            const int most = 3;
            string names = string.Join(", ", of.GetRange(0, Math.Min(of.Count, most)));
            return of.Count > most ? $"{names} and {of.Count - most:N0} more" : names;
        }

        // Says what an undo or redo over several files did, in the panel of the window it was asked in; a message says which
        // files were left when that panel is shut.
        private static void SettledStep(bool isUndo, int count, List<string> left)
        {
            string text = $"{(isUndo ? "Put back" : "Replaced again in")} {count:N0} {(count == 1 ? "file" : "files")}";
            string? note = left.Count == 0 ? null : $"{Names(left)} {(left.Count == 1 ? "was" : "were")} changed since and left as {(left.Count == 1 ? "it is" : "they are")}";
            RenderWindow window = UIActions.Invoking() ?? Engine.primary;
            if (In(window.ui?.uiRoot) is SearchPanelControl { isShown: true } panel)
            {
                panel.leftAlone = note == null ? null : new SearchNotice("left", note);
                panel.FillNotices();
                panel.isStale = true;
                panel.said = text;
                panel.saidVersion = panel.target?.version ?? 0;
                panel.Report();
            }
            else if (note != null && !ConfirmWindow.isOpen) ConfirmWindow.Ask(window, $"{text}. {note}.", null, ("OK", _ => { }));
        }

        static SearchPanelControl() => LinkedStep.settled += SettledStep;
        #endregion
    }
}
