using ArctisAurora.Core.Editing;

namespace ArctisAurora.Core.UI.Sheets
{
    // Cells of one layer before and after an edit.
    public sealed class SheetCellEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly SheetLayer layer;
        private readonly List<(int row, int column, string? before, string? after)> cells;

        public SheetCellEdit(SheetDocument document, SheetPage page, SheetLayer layer, List<(int, int, string?, string?)> cells)
        {
            this.document = document;
            this.page = page;
            this.layer = layer;
            this.cells = cells;
        }

        public void Undo()
        {
            foreach ((int row, int column, string? before, _) in cells)
                layer.Set(row, column, before);
            SheetBook.Changed(document, page, cells.Select(cell => (cell.row, cell.column)));
        }

        public void Redo()
        {
            foreach ((int row, int column, _, string? after) in cells)
                layer.Set(row, column, after);
            SheetBook.Changed(document, page, cells.Select(cell => (cell.row, cell.column)));
        }
    }

    // Cell formats of one page before and after an edit.
    public sealed class SheetFormatEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly List<(int row, int column, SheetFormat before, SheetFormat after)> cells;

        public SheetFormatEdit(SheetDocument document, SheetPage page, List<(int, int, SheetFormat, SheetFormat)> cells)
        {
            this.document = document;
            this.page = page;
            this.cells = cells;
        }

        public void Undo()
        {
            foreach ((int row, int column, SheetFormat before, _) in cells)
                page.SetFormat(row, column, before);
            SheetBook.Changed(document, page, []);
        }

        public void Redo()
        {
            foreach ((int row, int column, _, SheetFormat after) in cells)
                page.SetFormat(row, column, after);
            SheetBook.Changed(document, page, []);
        }
    }

    // A page's merges before and after one was made or split.
    public sealed class SheetMergeEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly SheetRange[] before;
        private readonly SheetRange[] after;

        public SheetMergeEdit(SheetDocument document, SheetPage page, SheetRange[] before, SheetRange[] after)
        {
            this.document = document;
            this.page = page;
            this.before = before;
            this.after = after;
        }

        public void Undo() => Apply(before);

        public void Redo() => Apply(after);

        private void Apply(SheetRange[] merges)
        {
            page.merges.Clear();
            page.merges.AddRange(merges);
            SheetBook.Changed(document, page, []);
        }
    }

    // A page's frozen rows and columns before and after.
    public sealed class SheetFreezeEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly (int rows, int columns) before;
        private readonly (int rows, int columns) after;

        public SheetFreezeEdit(SheetDocument document, SheetPage page, (int rows, int columns) after)
        {
            this.document = document;
            this.page = page;
            before = (page.frozenRows, page.frozenColumns);
            this.after = after;
        }

        public void Undo() => Apply(before);

        public void Redo() => Apply(after);

        private void Apply((int rows, int columns) frozen)
        {
            (page.frozenRows, page.frozenColumns) = frozen;
            SheetBook.Changed(document, page, []);
        }
    }

    // A page's print settings before and after; null is the defaults.
    public sealed class SheetPrintEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly SheetPrint? before;
        private readonly SheetPrint after;

        public SheetPrintEdit(SheetDocument document, SheetPage page, SheetPrint after)
        {
            this.document = document;
            this.page = page;
            before = page.print;
            this.after = after;
        }

        public void Undo() => Apply(before);

        public void Redo() => Apply(after);

        private void Apply(SheetPrint? print)
        {
            page.print = print;
            SheetBook.Changed(document, page, []);
        }
    }

    // A page's filter before and after,with the rows each hides; null is none.
    public sealed class SheetFilterEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly SheetFilter? before;
        private readonly SheetFilter? after;

        public SheetFilterEdit(SheetDocument document, SheetPage page, SheetFilter? after)
        {
            this.document = document;
            this.page = page;
            before = page.filter;
            this.after = after;
        }

        public void Undo() => Apply(before);

        public void Redo() => Apply(after);

        private void Apply(SheetFilter? filter)
        {
            page.filter = filter;
            SheetBook.Changed(document, page, []);
        }
    }

    // One column's width or row's height before and after a drag; null is the default size.
    public sealed class SheetBandEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly bool column;
        private readonly int index;
        private readonly float? before;
        private readonly float? after;

        public SheetBandEdit(SheetDocument document, SheetPage page, bool column, int index, float? before, float? after)
        {
            this.document = document;
            this.page = page;
            this.column = column;
            this.index = index;
            this.before = before;
            this.after = after;
        }

        public void Undo() => Apply(before);

        public void Redo() => Apply(after);

        private void Apply(float? size)
        {
            Dictionary<int, float> bands = column ? page.columnWidths : page.rowHeights;
            if (size is float value) bands[index] = value;
            else bands.Remove(index);
            SheetBook.Changed(document, page, []);
        }
    }

    // A page added at, or removed from, an index.
    public sealed class SheetPageEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly int index;
        private readonly SheetPage page;
        private readonly bool added;

        public SheetPageEdit(SheetDocument document, int index, SheetPage page, bool added)
        {
            this.document = document;
            this.index = index;
            this.page = page;
            this.added = added;
        }

        public void Undo() => Apply(!added);

        public void Redo() => Apply(added);

        private void Apply(bool present)
        {
            if (present) document.pages.Insert(index, page);
            else document.pages.Remove(page);
            SheetBook.Restructured(document);
        }
    }

    // A layer added at, or removed from, an index of its page.
    public sealed class SheetLayerEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly int index;
        private readonly SheetLayer layer;
        private readonly bool added;

        public SheetLayerEdit(SheetDocument document, SheetPage page, int index, SheetLayer layer, bool added)
        {
            this.document = document;
            this.page = page;
            this.index = index;
            this.layer = layer;
            this.added = added;
        }

        public void Undo() => Apply(!added);

        public void Redo() => Apply(added);

        private void Apply(bool present)
        {
            if (present) page.layers.Insert(index, layer);
            else page.layers.Remove(layer);
            SheetBook.Restructured(document);
        }
    }

    // A layer shown or hidden; undo and redo both flip it.
    public sealed class SheetLayerShowEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetLayer layer;

        public SheetLayerShowEdit(SheetDocument document, SheetPage page, SheetLayer layer)
        {
            this.document = document;
            this.layer = layer;
        }

        public void Undo() => Flip();

        public void Redo() => Flip();

        private void Flip()
        {
            layer.visible = !layer.visible;
            SheetBook.Restructured(document);
        }
    }

    // A page's name before and after, with every reference to it.
    public sealed class SheetPageRenameEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly string before;
        private readonly string after;

        public SheetPageRenameEdit(SheetDocument document, SheetPage page, string before, string after)
        {
            this.document = document;
            this.page = page;
            this.before = before;
            this.after = after;
        }

        public void Undo() => Apply(after, before);

        public void Redo() => Apply(before, after);

        private void Apply(string from, string to)
        {
            page.name = to;
            SheetBook.PageRenamed(document, from, to);
        }
    }

    // A fixed page's rows and columns before and after it grew.
    public sealed class SheetSizeEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly (int rows, int columns) before;
        private readonly (int rows, int columns) after;

        public SheetSizeEdit(SheetDocument document, SheetPage page, (int rows, int columns) before, (int rows, int columns) after)
        {
            this.document = document;
            this.page = page;
            this.before = before;
            this.after = after;
        }

        public void Undo() => Apply(before);

        public void Redo() => Apply(after);

        private void Apply((int rows, int columns) size)
        {
            (page.rows, page.columns) = size;
            SheetBook.Changed(document, page, []);
        }
    }

    // Empty rows or columns inserted before an index, with every reference to the bands they moved.
    public sealed class SheetInsertEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly bool column;
        private readonly int at;
        private readonly int count;

        public SheetInsertEdit(SheetDocument document, SheetPage page, bool column, int at, int count)
        {
            this.document = document;
            this.page = page;
            this.column = column;
            this.at = at;
            this.count = count;
        }

        public void Undo() => Apply(-count);

        public void Redo() => Apply(count);

        private void Apply(int by)
        {
            page.Shift(column, at, by);
            SheetBook.Shifted(document, page, column, at, by);
        }
    }

    // Rows or columns deleted together, with what they held, the page's merges and every formula of the document that read them.
    public sealed class SheetDeleteEdit : IEditRecord
    {
        private readonly SheetDocument document;
        private readonly SheetPage page;
        private readonly bool column;
        private readonly SheetCut cut;

        // what the last Redo took out or rewrote, each at its place before it
        private readonly List<(SheetLayer layer, long key, string raw)> cells = new List<(SheetLayer, long, string)>();
        private readonly List<(long key, SheetFormat format)> formats = new List<(long, SheetFormat)>();
        private readonly List<(int index, float size)> bands = new List<(int, float)>();
        private readonly List<SheetRange> merges = new List<SheetRange>();
        private (int rows, int columns) size;
        private (int rows, int columns) frozen;
        private SheetFilter? filter;
        private SheetPrint? print;

        public SheetDeleteEdit(SheetDocument document, SheetPage page, bool column, SheetCut cut)
        {
            this.document = document;
            this.page = page;
            this.column = column;
            this.cut = cut;
        }

        public void Undo()
        {
            page.Uncut(column, cut);
            (page.rows, page.columns) = size;
            (page.frozenRows, page.frozenColumns) = frozen;
            page.filter = filter;
            page.print = print;
            foreach ((SheetLayer layer, long key, string raw) in cells)
                layer.Set(SheetDocument.RowOf(key), SheetDocument.ColumnOf(key), raw);
            foreach ((long key, SheetFormat format) in formats)
                page.formats[key] = format;
            foreach ((int index, float band) in bands)
                (column ? page.columnWidths : page.rowHeights)[index] = band;
            page.merges.Clear();
            page.merges.AddRange(merges);
            SheetBook.Restructured(document);
        }

        public void Redo()
        {
            cells.Clear();
            formats.Clear();
            bands.Clear();
            merges.Clear();
            merges.AddRange(page.merges);
            size = (page.rows, page.columns);
            frozen = (page.frozenRows, page.frozenColumns);
            filter = page.filter;
            print = page.print;

            foreach (SheetLayer layer in page.layers)
                foreach ((long key, SheetCell cell) in layer.cells)
                    if (IsDeleted(key)) cells.Add((layer, key, cell.raw));
            SheetBook.RewriteDeleted(document, page, column, cut, cells);
            foreach ((long key, SheetFormat format) in page.formats)
                if (IsDeleted(key)) formats.Add((key, format));
            foreach ((int index, float band) in column ? page.columnWidths : page.rowHeights)
                if (cut.Contains(index)) bands.Add((index, band));

            page.Cut(column, cut);
            SheetBook.Restructured(document);
        }

        private bool IsDeleted(long key) => cut.Contains(column ? SheetDocument.ColumnOf(key) : SheetDocument.RowOf(key));
    }
}
