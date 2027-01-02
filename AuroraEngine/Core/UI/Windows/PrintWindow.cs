using ArctisAurora.Core.Filing;
using ArctisAurora.Core.Registry;
using ArctisAurora.Core.Rendering;
using ArctisAurora.Core.UI.Controls;
using ArctisAurora.Core.UI.Document;
using ArctisAurora.Core.UI.EditingBar;
using ArctisAurora.Core.UI.Sheets;
using ArctisAurora.Core.UI.Text;
using ArctisAurora.EngineWork;
using ArctisAurora.EngineWork.Rendering;
using System.Globalization;

namespace ArctisAurora.Core.UI.Windows
{
    // An open file as the print window sees it: its sheets of paper, and the settings of the page each is of.
    internal abstract class PrintSource
    {
        public readonly Control editor;
        public readonly string name;

        protected PrintSource(Control editor, string name)
        {
            this.editor = editor;
            this.name = name;
        }

        public abstract RecordedPage[] Read();

        // Which page of the file a sheet of paper is of.
        public virtual object? OwnerOf(int index) => null;

        // The page layout behind a sheet of paper; null when it is not set here.
        public virtual PageLayout? PaperOf(int index) => null;

        public virtual void SetPaper(int index, PageLayout paper) { }

        // A sheet's print settings; null for any other file.
        public virtual SheetPrint? PrintOf(int index) => null;

        public virtual void SetPrint(int index, Action<SheetPrint> change) { }
    }

    internal sealed class NotePrintSource : PrintSource
    {
        private readonly DocumentEditorControl note;

        public NotePrintSource(DocumentEditorControl note, string name) : base(note, name) => this.note = note;

        public override RecordedPage[] Read() => PdfExport.Pages(DocumentXml.ToXml(note.activeDocument));

        public override PageLayout? PaperOf(int index) => note.activeDocument?.readOnly == false ? note.Page : null;

        public override void SetPaper(int index, PageLayout paper) => note.SetPage(paper);
    }

    internal sealed class SheetPrintSource : PrintSource
    {
        private readonly SheetEditorControl sheet;
        private SheetPage[] owners = Array.Empty<SheetPage>();

        public SheetPrintSource(SheetEditorControl sheet, string name) : base(sheet, name) => this.sheet = sheet;

        public override RecordedPage[] Read() => sheet.PaperPages(out owners);

        public override object? OwnerOf(int index) => owners[index];

        public override PageLayout? PaperOf(int index) => PrintOf(index)?.paper;

        public override void SetPaper(int index, PageLayout paper) => SetPrint(index, print => print.paper = paper);

        // a CSV has nowhere to keep any
        public override SheetPrint? PrintOf(int index) => sheet.document.isCsv ? null : SheetEditorControl.PrintOf(owners[index]);

        public override void SetPrint(int index, Action<SheetPrint> change) => sheet.SetPrint(owners[index], change);
    }

    // Pages already read, whose file sets its own paper.
    internal sealed class FixedPrintSource : PrintSource
    {
        private readonly RecordedPage[] pages;

        public FixedPrintSource(Control editor, string name, RecordedPage[] pages) : base(editor, name) => this.pages = pages;

        public override RecordedPage[] Read() => pages;
    }

    // Shows a file's sheets of paper as they print, with the printer's choices and the page's settings. One window at a time.
    public static class PrintWindow
    {
        private const string windowName = "print";
        private const string document = "print";

        private static readonly string[] marginNames = { "Normal", "Narrow", "Wide", "None" };
        private static readonly float[] marginSizes = { 25.4f, 12.7f, 50.8f, 0f };
        private const int mostCopies = 999;

        private static RenderWindow? window;
        private static PrintSource source = null!;
        private static RecordedPage[] pages = Array.Empty<RecordedPage>();
        private static int shown;
        private static PrintOptions options;

        // whether the driver's own window is open
        private static bool isAsking;

        private static WindowRoot root = null!;
        private static PagePreviewControl preview = null!;
        private static DropdownControl printer = null!;
        private static DropdownControl colour = null!;
        private static DropdownControl sides = null!;

        #region ---- opening ----
        internal static unsafe void Open(RenderWindow over, PrintSource from)
        {
            RecordedPage[] read = from.Read();
            if (read.Length == 0)
            {
                ConfirmWindow.Ask(over, $"There is nothing to print in \"{from.name}\".", null, ("Close", static _ => { }));
                return;
            }

            source = from;
            pages = read;
            shown = 0;
            if (Engine.windows.TryGetValue(windowName, out RenderWindow? open) && !open.closeRequested)
            {
                Load();
                open.os.Show();
                open.os.Focus();
                return;
            }

            root = (WindowRoot)Control.ParseXML(document);
            uint width = UIScaling.ToPixels(over, (uint)root.preferredWidth);
            uint height = UIScaling.ToPixels(over, (uint)root.preferredHeight);
            window = Engine.OpenMenuWindow(windowName, width, height, true);
            window.ui.uiRoot = root;
            Wire();
            root.FitTo(window.os.windowSize);
            Load();
            BeginKeys(window);

            AGlfwWindow._glfw.GetWindowPos(over.os.handle, out int x, out int y);
            AGlfwWindow._glfw.GetWindowSize(over.os.handle, out int w, out int h);
            window.os.SetPosition(x + (w - (int)width) / 2, y + (h - (int)height) / 2);
            window.os.Show();
            window.os.Focus();
            window.os.SeedIsInWindow();
        }

        private static Control Part(string name) => root.FindByName("PrintWindow." + name);

        private static TextBoxControl Box(string name) => (TextBoxControl)Part(name);

        private static void Wire()
        {
            preview = (PagePreviewControl)Part("Preview");
            preview.onTurn = Turn;

            printer = (DropdownControl)Part("Printer");
            printer.options = Printers.Names();
            printer.selected = printer.options.Count > 0 ? printer.options[0] : "No printer";
            printer.onPicked = _ => PickPrinter();
            colour = (DropdownControl)Part("Colour");
            colour.onPicked = picked =>
            {
                options.isGrey = picked == colour.options[1];
                ShowPage();
            };
            sides = (DropdownControl)Part("Sides");
            sides.onPicked = picked => options.isTwoSided = picked == sides.options[1];
            if (!OperatingSystem.IsWindows()) Part("DriverRow").Hide();
            PickPrinter();

            Box("Pages").onEdited = _ => ShowProblem(null);
            void CheckRange() { if (!TryPages(out _)) ShowRange(); }
            Box("Pages").onBlur = CheckRange;
            Box("Pages").onCommit = _ => CheckRange();

            DropdownControl paper = (DropdownControl)Part("Paper");
            PageSize[] sizes = Enum.GetValues<PageSize>();
            string[] names = new string[sizes.Length - 1];
            for (int i = 0; i < names.Length; i++) names[i] = sizes[i].ToString();
            paper.options = names;
            paper.onPicked = picked => ChangePaper(page => page.size = Enum.Parse<PageSize>(picked));
            DropdownControl margins = (DropdownControl)Part("Margins");
            margins.options = marginNames;
            margins.onPicked = picked => ChangePaper(page =>
                page.marginTop = page.marginBottom = page.marginLeft = page.marginRight = marginSizes[Array.IndexOf(marginNames, picked)]);

            Takes("Scale", (print, scale) =>
            {
                print.scale = Math.Clamp(scale > 0 ? scale : 100, SheetPrint.leastScale, SheetPrint.mostScale);
                print.pagesWide = print.pagesTall = 0;
            });
            Takes("Wide", (print, count) =>
            {
                print.pagesWide = Math.Min(count, SheetPrint.mostPages);
                print.scale = 100;
            });
            Takes("Tall", (print, count) =>
            {
                print.pagesTall = Math.Min(count, SheetPrint.mostPages);
                print.scale = 100;
            });
            ((CheckBoxControl)Part("GridLines")).onChanged = isOn => ChangePrint(print => print.hasGridLines = isOn);
        }

        // A box whose number goes into the sheet's print settings; an empty one is 0, and one that does not read goes back.
        private static void Takes(string name, Action<SheetPrint, int> set)
        {
            TextBoxControl box = Box(name);
            string before = string.Empty;
            void Commit()
            {
                string typed = box.text.Trim().TrimEnd('%').Trim();
                int number = 0;
                if (typed.Length > 0 && !int.TryParse(typed, NumberStyles.None, CultureInfo.InvariantCulture, out number)) Later(ShowSettings);
                else if (box.text != before) ChangePrint(print => set(print, number));
            }
            box.onCommit = _ => Commit();
            box.onBlur = Commit;
            shownTexts[name] = text =>
            {
                before = text;
                if (box.text != text) box.text = text;
            };
        }

        // what writes each of those boxes
        private static readonly Dictionary<string, Action<string>> shownTexts = new Dictionary<string, Action<string>>();

        private static void BeginKeys(RenderWindow opened)
        {
            Control? before = UIEngine.activeControl;
            Control choices = Part("Options");
            UIEngine.SetActiveControl(choices);

            KeyWalker walker = KeyWalker.Begin(choices, Part("Print"));
            walker.isUsed = () => !opened.closeRequested && ReferenceEquals(UIEngine.WindowOf(UIEngine.activeControl), opened);
            walker.onCancel = () => WindowActions.Close(opened);
            walker.onEnded = () => Engine.Post(() =>
            {
                if (UIEngine.activeControl == null && before is { destroyed: false }) UIEngine.SetActiveControl(before);
            });
        }
        #endregion

        #region ---- showing ----
        private static void Load()
        {
            ((LabelControl)Part("Title")).text = $"Print {source.name}";
            Box("Pages").text = string.Empty;
            ShowProblem(null);
            ShowPage();
        }

        // Reads the file's pages again after a setting changed, staying on the same page of the file.
        private static void Reload()
        {
            object? owner = source.OwnerOf(shown);
            int first = shown;
            while (first > 0 && Equals(source.OwnerOf(first - 1), owner)) first--;
            int within = shown - first;

            RecordedPage[] read = source.Read();
            if (read.Length == 0)
            {
                WindowActions.Close(window!);
                return;
            }

            pages = read;
            shown = 0;
            while (shown < pages.Length - 1 && !Equals(source.OwnerOf(shown), owner)) shown++;
            while (within-- > 0 && shown < pages.Length - 1 && Equals(source.OwnerOf(shown + 1), owner)) shown++;
            ShowProblem(null);
            ShowPage();
        }

        private static void ShowPage()
        {
            preview.Show(pages[shown], options.isGrey);
            ((LabelControl)Part("Count")).text = $"{shown + 1} of {pages.Length}";
            ShowSettings();
        }

        // Writes the settings of the page shown.
        private static void ShowSettings()
        {
            PageLayout? paper = source.PaperOf(shown);
            Part("PageRows").hidden = paper == null;
            if (paper != null)
            {
                ((DropdownControl)Part("Paper")).selected = BarMenus.PaperCaption(paper);
                int margin = paper.marginTop == paper.marginBottom && paper.marginLeft == paper.marginRight && paper.marginTop == paper.marginLeft
                    ? Array.IndexOf(marginSizes, paper.marginTop)
                    : -1;
                ((DropdownControl)Part("Margins")).selected = margin >= 0 ? marginNames[margin] : "Custom";
                Part("PortraitMark").hidden = paper.landscape;
                Part("LandscapeMark").hidden = !paper.landscape;
            }

            SheetPrint? print = source.PrintOf(shown);
            Part("SheetRows").hidden = print == null;
            if (print == null) return;

            shownTexts["Scale"](print.IsFitted ? string.Empty : print.scale.ToString(CultureInfo.InvariantCulture) + "%");
            shownTexts["Wide"](print.pagesWide > 0 ? print.pagesWide.ToString(CultureInfo.InvariantCulture) : string.Empty);
            shownTexts["Tall"](print.pagesTall > 0 ? print.pagesTall.ToString(CultureInfo.InvariantCulture) : string.Empty);
            ((CheckBoxControl)Part("GridLines")).isChecked = print.hasGridLines;
        }

        private static void ShowProblem(string? problem)
        {
            Part("ProblemRow").hidden = problem == null;
            if (problem != null) ((LabelControl)Part("Problem")).text = problem;
        }

        private static void ShowRange() => ShowProblem($"Use 1 to {pages.Length}");

        private static void Turn(int by)
        {
            int next = Math.Clamp(shown + by, 0, pages.Length - 1);
            if (next == shown) return;

            shown = next;
            ShowPage();
        }

        private static bool IsOpen => window != null && Engine.windows.TryGetValue(windowName, out RenderWindow? open) && !open.closeRequested;

        [A_XSDActionDependency("Print.PreviousPage", "Input", "Shows the page before in the print window")]
        public static void PreviousPage()
        {
            if (IsOpen) Turn(-1);
        }

        [A_XSDActionDependency("Print.NextPage", "Input", "Shows the page after in the print window")]
        public static void NextPage()
        {
            if (IsOpen) Turn(1);
        }
        #endregion

        #region ---- page settings ----
        // Writes the window once the press that left a box is done with the box it went to.
        private static void Later(Action show) => Engine.Post(() => { if (IsOpen) show(); });

        private static void ChangePaper(Action<PageLayout> change)
        {
            if (source.editor.destroyed) return;

            BarMenus.EditPage(source.PaperOf(shown), paper => source.SetPaper(shown, paper), change);
            Later(Reload);
        }

        private static void ChangePrint(Action<SheetPrint> change)
        {
            if (source.editor.destroyed) return;

            source.SetPrint(shown, change);
            Later(Reload);
        }

        [A_XSDActionDependency("Print.Portrait", "UI", "Stands the paper upright in the print window")]
        public static void Portrait() => ChangePaper(page => page.landscape = false);

        [A_XSDActionDependency("Print.Landscape", "UI", "Lays the paper on its side in the print window")]
        public static void Landscape() => ChangePaper(page => page.landscape = true);
        #endregion

        #region ---- printing ----
        private static bool HasPrinter => printer.options.Count > 0;

        // The choices this printer has, starting over from its own settings.
        private static void PickPrinter()
        {
            options = new PrintOptions { printer = printer.selected };
            bool hasColour = false;
            bool hasTwoSides = false;
            if (HasPrinter) Printers.Abilities(options.printer, out hasColour, out hasTwoSides);
            Part("ColourRow").hidden = !hasColour;
            Part("SidesRow").hidden = !hasTwoSides;
            ShowOptions();
        }

        private static void ShowOptions()
        {
            colour.selected = colour.options[options.isGrey ? 1 : 0];
            sides.selected = sides.options[options.isTwoSided ? 1 : 0];
            if (pages.Length > 0) preview.Show(pages[shown], options.isGrey);
        }

        [A_XSDActionDependency("Print.DriverSettings", "UI", "Opens the picked printer's own settings")]
        public static void DriverSettings()
        {
            if (isAsking || !HasPrinter || window == null) return;

            isAsking = true;
            PrintOptions asked = options;
            nint owner = window.os.Hwnd;
            Thread thread = new Thread(() =>
            {
                bool isPicked = false;
                string? failure = null;
                try { isPicked = Printers.AskDriver(owner, ref asked); }
                catch (Exception e) { failure = e.Message; }

                Engine.Post(() =>
                {
                    isAsking = false;
                    if (!IsOpen) return;
                    if (failure != null) ConfirmWindow.Ask(window!, $"The settings of \"{asked.printer}\" did not open. {failure}", null, ("Close", static _ => { }));
                    if (!isPicked || options.printer != asked.printer) return;

                    options = asked;
                    ShowOptions();
                });
            });
            thread.IsBackground = true;
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        [A_XSDActionDependency("Print.Send", "UI", "Prints with the print window's choices and closes it")]
        public static void Send()
        {
            if (!IsOpen || isAsking) return;
            if (!HasPrinter)
            {
                ShowProblem("No printer found");
                return;
            }
            if (!TryPages(out RecordedPage[] picked))
            {
                ShowRange();
                return;
            }
            if (PrintJob.isOpen)
            {
                ShowProblem("Still printing");
                return;
            }

            PrintOptions sent = options;
            sent.copies = int.TryParse(Box("Copies").text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int copies) ? Math.Clamp(copies, 1, mostCopies) : 1;
            PrintSource from = source;
            PrintJob.Print(picked, from.name, sent, failure =>
            {
                if (!from.editor.destroyed)
                    ConfirmWindow.Ask(UIEngine.WindowOf(from.editor), $"\"{from.name}\" was not printed. {failure}", null, ("Close", static _ => { }));
            });
            WindowActions.Close(window!);
        }

        // The pages typed, "1-3, 5" in that order, or every one; false when it does not read or names one there is not.
        private static bool TryPages(out RecordedPage[] picked)
        {
            picked = pages;
            string typed = Box("Pages").text.Trim();
            if (typed.Length == 0 || typed.Equals("all", StringComparison.OrdinalIgnoreCase)) return true;

            string[] parts = typed.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            List<RecordedPage> found = new List<RecordedPage>(pages.Length);
            foreach (string part in parts)
            {
                int dash = part.IndexOf('-');
                if (!int.TryParse(dash < 0 ? part : part[..dash].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int first)) return false;
                int last = first;
                if (dash >= 0 && !int.TryParse(part[(dash + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out last)) return false;
                if (first < 1 || last < first || last > pages.Length) return false;
                for (int number = first; number <= last; number++) found.Add(pages[number - 1]);
            }
            if (found.Count == 0) return false;

            picked = found.ToArray();
            return true;
        }
        #endregion
    }
}
