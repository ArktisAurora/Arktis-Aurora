using ArctisAurora.Core.ECS.EngineEntity;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Search;
using ArctisAurora.Core.UI.Containers;
using ArctisAurora.Core.UI.Containers.Tabs;
using ArctisAurora.Core.UI.Containers.Workspace;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Graph;
using ArctisAurora.Core.UI.Notes;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;

namespace ArctisAurora.Core.UI.Search
{
    public enum SearchSwitch
    {
        MatchCase, MatchAccents, WholeWord, Pattern
    }

    // One of the switches beside the query.
    public readonly struct SearchSwitchItem : IListItem
    {
        public readonly SearchSwitch which;
        public readonly PaletteRole ground;
        public readonly PaletteRole ink;
        public readonly AccentRole accent;

        public object Key => which;
        public bool isIcon => which is SearchSwitch.MatchAccents or SearchSwitch.WholeWord;
        public string icon => which == SearchSwitch.MatchAccents ? "match-accents" : "whole-word";
        public string text => which == SearchSwitch.MatchCase ? "Aa" : ".*";
        public string explanation => which switch
        {
            SearchSwitch.MatchCase => "Match Case",
            SearchSwitch.MatchAccents => "Match Accents",
            SearchSwitch.WholeWord => "Whole Word",
            _ => "Regular Expression"
        };

        public SearchSwitchItem(SearchSwitch which, bool isOn)
        {
            this.which = which;
            ground = isOn ? PaletteRole.SubField : PaletteRole.Clear;
            ink = isOn ? PaletteRole.Accent : PaletteRole.MutedInk;
            accent = isOn ? AccentRole.Under : AccentRole.None;
        }
    }

    // Finds and replaces text in the document its window's focused pane shows, or in whole vaults.
    [A_XSDType("SearchPanel", "UI")]
    public sealed partial class SearchPanelControl : StackPanelControl, ISidePanel
    {
        private const int switchCount = 4;

        // its parts, in SearchPanel.ui.axml
        private readonly TextBoxControl queryBox;
        private readonly TextBoxControl replaceBox;
        private readonly ContainerControl scopes;
        private readonly ContainerControl notices;
        private readonly ContainerControl switches;
        private readonly RevealControl replaceRow;
        private readonly Control replaceShut;
        private readonly Control replaceOpen;
        private readonly LabelControl count;
        private readonly LabelControl problem;
        private readonly Control problemEdge;
        private readonly SearchHitsControl hits;

        private readonly bool[] isOn = new bool[switchCount];
        private readonly SearchSwitchItem[] switchItems = new SearchSwitchItem[switchCount];

        // what is looked for and what goes in its place, kept through an Escape in either box
        private TextQuery query = new TextQuery("");
        private string replacement = "";

        // the document it is looked for in
        private WorkspaceControl? workspace;
        private IFindable? target;
        private string? targetPath;
        private PaletteRole colour;
        private string title = "";
        private bool isShown;

        // the version last asked about, what was found and the hit picked in it
        private readonly DocumentScan scan = new DocumentScan();
        private int askedVersion;
        private FindResult? result;
        private int picked;

        // the last result handed on, which the hit list and the document may still draw
        private FindResult? shown;

        // where the next result's picked hit is looked for from, and whether the document goes to it
        private int fromPiece;
        private int fromStart;
        private bool goesToPicked;

        // what a replace has to say, for as long as the document stays as it left it
        private string? said;
        private int saidVersion;

        private bool hasHits => result is { hits.Length: > 0 } && target != null && result.version == target.version;

        public SearchPanelControl()
        {
            ParseXML("search-panel", this);
            queryBox = (TextBoxControl)FindByName("SearchPanel.Query");
            replaceBox = (TextBoxControl)FindByName("SearchPanel.With");
            scopes = (ContainerControl)FindByName("SearchPanel.Scopes");
            notices = (ContainerControl)FindByName("SearchPanel.Notices");
            switches = (ContainerControl)FindByName("SearchPanel.Switches");
            replaceRow = (RevealControl)FindByName("SearchPanel.Replace");
            replaceShut = FindByName("SearchPanel.ReplaceShut");
            replaceOpen = FindByName("SearchPanel.ReplaceOpen");
            count = (LabelControl)FindByName("SearchPanel.Count");
            problem = (LabelControl)FindByName("SearchPanel.Problem");
            problemEdge = FindByName("SearchPanel.ProblemEdge");
            hits = (SearchHitsControl)FindByName("SearchPanel.Hits");
            hits.Attach();
            hits.pressed = hit =>
            {
                if (isInVaults)
                {
                    OpenHit(hit, true);
                    return;
                }
                GoTo(hit);
                target?.TakeFocus();
            };

            queryBox.onEdited = _ => Changed();
            queryBox.onCommit = _ =>
            {
                if (isInVaults) OpenHit(vaultPicked, false);
                else Step(1);
                Return(queryBox);
            };
            queryBox.onCancel = Leave;
            replaceBox.onEdited = text => replacement = text;
            replaceBox.onCommit = _ =>
            {
                ReplacePicked();
                Return(replaceBox);
            };
            replaceBox.onCancel = Leave;
            FillScopes();
            FillSwitches();
            Report();
        }

        // The panel in a window's tree; null for a window without one.
        public static SearchPanelControl? In(Control? control)
        {
            if (control == null) return null;
            if (control is SearchPanelControl panel) return panel;

            List<Entity> parts = control.children;
            for (int i = 0; i < parts.Count; i++)
                if (parts[i] is Control part && In(part) is SearchPanelControl found) return found;
            return null;
        }

        #region ---- opening ----
        public void Opened()
        {
            isShown = true;
            SetTicking(true);
            Focus();
            AskVaults();
        }

        public void Closed()
        {
            isShown = false;
            vaultScan.Ask();
            SetTicking(false);
            if (HoldsFocus()) target?.TakeFocus();
            Follow(null);
        }

        // Puts the caret in the query, all of it selected.
        internal void Focus()
        {
            UIEngine.SetActiveControl(queryBox);
            queryBox.Focus();
        }

        private bool HoldsFocus()
        {
            for (Control? control = UIEngine.activeControl; control != null; control = control.parent as Control)
                if (ReferenceEquals(control, this)) return true;
            return false;
        }

        // Goes on editing a box that Enter ended.
        private static void Return(TextBoxControl box)
        {
            box.Focus();
            box.MoveCaret(CaretMove.LineEnd, false);
        }

        // Back to the document, with what was typed kept.
        private void Leave()
        {
            queryBox.text = query.text;
            replaceBox.text = replacement;
            target?.TakeFocus();
        }

        internal void LeaveToDocument() => target?.TakeFocus();

        internal void ToggleReplace() => ShowReplace(!replaceRow.isOpen);

        internal void ShowReplace(bool isShown)
        {
            replaceRow.Slide(isShown);
            if (isShown)
            {
                replaceShut.Hide();
                replaceOpen.Show();
                return;
            }
            replaceOpen.Hide();
            replaceShut.Show();
        }
        #endregion

        #region ---- finding ----
        public override void OnTick()
        {
            base.OnTick();
            FollowDocument();
            FollowVaults();
        }

        // Follows the focused pane's document and its edits.
        private void FollowDocument()
        {
            if (workspace == null || workspace.destroyed)
            {
                Control root = this;
                while (root.parent is Control up) root = up;
                workspace = WorkspaceControl.In(root);
            }

            IFileEditor? editor = workspace?.FocusedEditor();
            if (!ReferenceEquals(editor?.findable, target))
            {
                Follow(editor);
                return;
            }
            if (target == null || target.version == askedVersion) return;

            isStale = true;
            if (result != null && result.version == askedVersion && result.hits.Length > 0 && picked >= 0)
            {
                fromPiece = result.hits[picked].piece;
                fromStart = result.hits[picked].start;
            }
            Ask();
        }

        // Looks in another document from its start; null looks in none.
        private void Follow(IFileEditor? editor)
        {
            if (target is Control { destroyed: false }) target.Mark(null, 0);
            target = editor?.findable;
            targetPath = editor?.path;
            title = targetPath != null ? LinksPanelControl.NameOf(targetPath) : "this document";
            colour = GraphViewControl.RoleOf(targetPath ?? "");
            result = null;
            if (!isInVaults) said = null;
            isStale |= scope == SearchScope.Vault && isShown;
            fromPiece = 0;
            fromStart = 0;
            goesToPicked = false;
            Ask();
        }

        internal void Toggle(SearchSwitch which)
        {
            isOn[(int)which] = !isOn[(int)which];
            FillSwitches();
            Changed();
        }

        private void FillSwitches()
        {
            for (int i = 0; i < switchItems.Length; i++)
                switchItems[i] = new SearchSwitchItem((SearchSwitch)i, isOn[i]);
            switches.Fill<SearchSwitchItem>(switchItems);
        }

        // Another query, looked for from the document's start.
        private void Changed()
        {
            query = new TextQuery(queryBox.text, isOn[(int)SearchSwitch.MatchCase], isOn[(int)SearchSwitch.MatchAccents],
                isOn[(int)SearchSwitch.WholeWord], isOn[(int)SearchSwitch.Pattern]);
            said = null;
            leftAlone = null;
            wanted = null;
            isPickedByHand = false;
            fromPiece = 0;
            fromStart = 0;
            goesToPicked = !isInVaults;
            Ask();
            AskVaults();
        }

        // Looks through the document as it is now, off the main thread.
        private void Ask()
        {
            int run = scan.Ask();
            askedVersion = target?.version ?? 0;
            if (target == null || query.IsTooShort || query.problem != null)
            {
                Found(null);
                return;
            }

            IFindable asked = target;
            FindPiece[] pieces = asked.Pieces();
            int version = askedVersion;
            TextQuery wanted = query;
            FindResult? inUse = shown;
            Task.Run(() =>
            {
                FindResult? found = scan.Run(run, pieces, version, wanted, inUse);
                if (found == null) return;
                Engine.Post(() => { if (!destroyed && scan.IsNewest(run) && asked.version == version) Found(found); });
            });
        }

        private void Found(FindResult? found)
        {
            result = found;
            shown = found;
            picked = isInVaults ? -1 : found?.HitFrom(fromPiece, fromStart) ?? 0;
            if (target is Control { destroyed: false }) target.Mark(found, picked);
            if (isInVaults)
            {
                GoToWanted();
                return;
            }

            hits.Show(found == null ? null : new DocumentRows(found, target!, colour, title));
            hits.Pick(picked);
            if (goesToPicked && hasHits)
            {
                goesToPicked = false;
                hits.ScrollToPicked();
                target!.Show(result!, picked);
            }
            Report();
        }
        #endregion

        #region ---- stepping ----
        // Goes on by a number of hits, round the ends.
        internal void Step(int by)
        {
            if (isInVaults) StepInVaults(by);
            else if (hasHits) GoTo((picked + by + result!.hits.Length) % result.hits.Length);
        }

        private void GoTo(int hit)
        {
            if (!hasHits) return;

            picked = hit;
            said = null;
            hits.Pick(hit);
            hits.ScrollToPicked();
            target!.Mark(result, hit);
            target.Show(result!, hit);
            Report();
        }

        // The count line, or what is wrong with the pattern.
        private void Report()
        {
            string? wrong = query.problem ?? (isInVaults ? vaultResult?.problem : result?.problem);
            if (wrong != null)
            {
                problem.text = (query.problem != null ? "Not a valid pattern: " : "The pattern was stopped: ") + wrong;
                count.Hide();
                problem.Show();
                problemEdge.Show();
                return;
            }

            if (said != null && !isInVaults && target?.version != saidVersion) said = null;
            count.text = said ?? (isInVaults ? ReportVaults() : target == null ? "Open a document to search it"
                : query.IsEmpty ? "Type to find"
                : query.IsTooShort ? $"Type {TextQuery.shortest} letters or more"
                : result == null || result.hits.Length == 0 ? "No results"
                : $"{picked + 1:N0} of {result.hits.Length:N0} in {title}");
            problem.Hide();
            problemEdge.Hide();
            count.Show();
        }
        #endregion

        #region ---- replacing ----
        // Replaces the picked hit and goes to the one after what was put in its place.
        internal void ReplacePicked()
        {
            if (isInVaults)
            {
                ReplaceInVaults(false);
                return;
            }
            if (!CanReplace()) return;

            FindHit hit = result!.hits[picked];
            FindPiece piece = result.pieces[hit.piece];
            if (piece.IsFixed)
            {
                Step(1);
                Say(piece.part == FindPart.Name ? "A page's name is not replaced" : "A formula's result is not replaced");
                return;
            }

            fromPiece = hit.piece;
            fromStart = hit.start + result.query.Replacements(piece.text, new FindHit[] { hit }, replacement)[0].Length;
            goesToPicked = true;
            said = null;
            target!.Replace(result, new int[] { picked }, replacement);
            Ask();
        }

        // Replaces every hit that can be, as one undo step.
        internal void ReplaceAll()
        {
            if (isInVaults)
            {
                ReplaceInVaults(true);
                return;
            }
            if (!CanReplace()) return;

            int[] every = new int[result!.hits.Length];
            int changed = 0;
            for (int i = 0; i < every.Length; i++)
                if (!result.pieces[result.hits[i].piece].IsFixed) every[changed++] = i;

            int left = every.Length - changed;
            if (changed > 0) target!.Replace(result, every.AsSpan(0, changed), replacement);
            fromPiece = 0;
            fromStart = 0;
            goesToPicked = false;
            Ask();
            Say(left == 0 ? $"Replaced {changed:N0}" : $"Replaced {changed:N0}, {left:N0} left as they were");
        }

        private bool CanReplace()
        {
            if (!hasHits) return false;
            if (target!.canReplace) return true;

            Say("This document cannot be changed");
            return false;
        }

        private void Say(string text)
        {
            said = text;
            saidVersion = target!.version;
            Report();
        }
        #endregion

        public override void OnDestroy()
        {
            scan.Ask();
            vaultScan.Ask();
            base.OnDestroy();
        }
    }
}
