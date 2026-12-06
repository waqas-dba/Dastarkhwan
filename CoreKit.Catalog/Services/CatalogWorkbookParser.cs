using System.Globalization;
using ClosedXML.Excel;
using CoreKit.Catalog.Contracts;

namespace CoreKit.Catalog.Services;

/// <summary>One parsed row before staging: the parser's output shape.</summary>
internal sealed record ParsedImportRow(
    string SheetName, int RowNumber, string? SectionName, string ProductName,
    string? NameUrdu, string? Description, decimal? Price, bool PriceIsFormula,
    IReadOnlyList<CatalogImportVariantCandidateDto> VariantCandidates, string? Error);

/// <summary>The parse outcome: rows, or the failure code that rejects the file.</summary>
internal sealed record ParsedWorkbook(IReadOnlyList<ParsedImportRow>? Rows, string? FailureCode);

/// <summary>
/// The .xlsx reader (CAT-13): ClosedXML over an already-sniffed byte array.
/// SECURITY POSTURE (spec §10.7): ClosedXML reads values only — macros are not
/// executed (the format reader ignores VBA), formulas are never calculated by
/// us; a formula price cell stages its CACHED value with a flag. All size,
/// sheet, row and column limits are enforced by the caller before parsing and
/// re-checked against the used ranges here.
///
/// LAYOUTS (spec §10.4): a sheet is read by its header row when one is found
/// among the first five rows (column synonyms: name/item/product, price/rate,
/// urdu, description, section/category) — extra unmapped columns whose values
/// are numeric become variant-candidate columns; without a header, the sheet
/// is the worksheet-per-category layout (sheet name = section; columns are
/// positional name/price/description). Merged cells read from the top-left of
/// their range, and a section value is forward-filled down its merged span.
/// Category HEADING rows (Layout B: a row whose only content is a single text
/// cell in the name column, optionally merged across) set the current section
/// for the rows that follow and never stage as products (D-078/F-4).
/// </summary>
internal static class CatalogWorkbookParser
{
    internal const int MaxSheets = 20;
    internal const int MaxRowsPerSheet = 5000;
    internal const int MaxColumns = 50;
    internal const int MaxStagedRows = 10000;

    private static readonly string[] NameSynonyms =
        { "name", "item", "item name", "product", "product name", "dish", "menu item", "title" };
    private static readonly string[] PriceSynonyms =
        { "price", "rate", "amount", "rs", "rs.", "pkr", "cost" };
    private static readonly string[] UrduSynonyms =
        { "urdu", "urdu name", "name urdu", "name (urdu)" };
    private static readonly string[] DescriptionSynonyms =
        { "description", "desc", "details", "detail" };
    private static readonly string[] SectionSynonyms =
        { "section", "category", "cat", "group" };

    public static ParsedWorkbook Parse(byte[] content)
    {
        XLWorkbook workbook;
        try
        {
            workbook = new XLWorkbook(new MemoryStream(content));
        }
        catch (Exception)
        {
            // Any structural failure to open the file is the same answer: this
            // is not a readable .xlsx workbook.
            return new ParsedWorkbook(null, "catalog.import_unreadable");
        }

        using (workbook)
        {
            if (workbook.Worksheets.Count > MaxSheets)
                return new ParsedWorkbook(null, "catalog.import_too_large");
            var rows = new List<ParsedImportRow>();
            foreach (var sheet in workbook.Worksheets)
            {
                var failure = ParseSheet(sheet, rows);
                if (failure is not null) return new ParsedWorkbook(null, failure);
                if (rows.Count > MaxStagedRows)
                    return new ParsedWorkbook(null, "catalog.import_too_large");
            }
            return new ParsedWorkbook(rows, null);
        }
    }

    private static string? ParseSheet(IXLWorksheet sheet, List<ParsedImportRow> rows)
    {
        var range = sheet.RangeUsed();
        if (range is null) return null;
        var rowCount = range.RowCount();
        var columnCount = range.ColumnCount();
        if (rowCount > MaxRowsPerSheet || columnCount > MaxColumns)
            return "catalog.import_too_large";
        var firstRow = range.FirstRow().RowNumber();
        var firstColumn = range.FirstColumn().ColumnNumber();

        // Header detection: the first row (within five) holding a name column.
        int headerRow = -1, nameCol = -1, priceCol = -1, urduCol = -1, descCol = -1, sectionCol = -1;
        var candidateCols = new List<(int Column, string Header)>();
        for (var r = firstRow; r < firstRow + Math.Min(5, rowCount) && headerRow < 0; r++)
        {
            var foundName = -1;
            var mapped = new Dictionary<int, string>();
            for (var c = firstColumn; c < firstColumn + columnCount; c++)
            {
                var header = TextOf(sheet.Cell(r, c))?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(header)) continue;
                if (NameSynonyms.Contains(header)) { foundName = c; mapped[c] = "name"; }
                else if (PriceSynonyms.Contains(header)) mapped[c] = "price";
                else if (UrduSynonyms.Contains(header)) mapped[c] = "urdu";
                else if (DescriptionSynonyms.Contains(header)) mapped[c] = "description";
                else if (SectionSynonyms.Contains(header)) mapped[c] = "section";
            }
            if (foundName < 0) continue;
            headerRow = r; nameCol = foundName;
            priceCol = mapped.FirstOrDefault(kv => kv.Value == "price").Key;
            if (priceCol == 0) priceCol = -1;
            urduCol = mapped.FirstOrDefault(kv => kv.Value == "urdu").Key;
            if (urduCol == 0) urduCol = -1;
            descCol = mapped.FirstOrDefault(kv => kv.Value == "description").Key;
            if (descCol == 0) descCol = -1;
            sectionCol = mapped.FirstOrDefault(kv => kv.Value == "section").Key;
            if (sectionCol == 0) sectionCol = -1;
            // Unmapped columns with a header are variant-candidate columns:
            // extra price columns are ambiguous by definition (spec §10.4), so
            // they stage as candidates for the merchant to accept, not prices.
            for (var c = firstColumn; c < firstColumn + columnCount; c++)
            {
                if (mapped.ContainsKey(c)) continue;
                var header = TextOf(sheet.Cell(r, c))?.Trim();
                if (!string.IsNullOrEmpty(header)) candidateCols.Add((c, header));
            }
        }

        string? currentSection = headerRow < 0 ? sheet.Name : null;
        var startRow = headerRow >= 0 ? headerRow + 1 : firstRow;
        for (var r = startRow; r < firstRow + rowCount; r++)
        {
            var nameCell = headerRow >= 0 ? sheet.Cell(r, nameCol) : sheet.Cell(r, firstColumn);
            var name = TextOf(nameCell);
            var priceCell = headerRow >= 0
                ? (priceCol > 0 ? sheet.Cell(r, priceCol) : null)
                : sheet.Cell(r, firstColumn + 1);
            string? priceError = null;
            var price = priceCell is null ? null : NumberOf(priceCell, out priceError);
            var isFormula = priceCell?.HasFormula ?? false;
            var urduCell = headerRow >= 0 && urduCol > 0 ? sheet.Cell(r, urduCol) : null;
            var urdu = urduCell is null ? null : TextOf(urduCell);
            var descCell = headerRow >= 0
                ? (descCol > 0 ? sheet.Cell(r, descCol) : null)
                : sheet.Cell(r, firstColumn + 2);
            var description = descCell is null ? null : TextOf(descCell);

            var candidates = new List<CatalogImportVariantCandidateDto>();
            foreach (var (column, header) in candidateCols)
            {
                var value = NumberOf(sheet.Cell(r, column), out _);
                if (value is not null) candidates.Add(new CatalogImportVariantCandidateDto(header, value));
            }

            var trimmedName = name?.Trim();

            // Layout B (spec §10.4, D-078/F-4): a category HEADING row — the
            // name cell carries the row's ONLY meaningful content — names the
            // section for the product rows that follow it (until the next
            // heading) and never stages as a product itself. Without this, a
            // headed sheet staged phantom price-less products named after its
            // categories ("Burgers", "Drinks").
            if (IsHeadingRow(sheet, r, firstColumn, columnCount, nameCell, trimmedName,
                    price, priceError, priceCell, urduCell, urdu, descCell, description,
                    candidates.Count))
            {
                currentSection = trimmedName;
                continue;
            }

            if (headerRow >= 0 && sectionCol > 0)
            {
                var section = TextOf(sheet.Cell(r, sectionCol));
                if (!string.IsNullOrWhiteSpace(section)) currentSection = section.Trim();
            }
            var anyContent = !string.IsNullOrWhiteSpace(trimmedName) || price is not null
                || !string.IsNullOrWhiteSpace(description) || candidates.Count > 0;
            if (!anyContent) continue;

            string? error = null;
            if (string.IsNullOrWhiteSpace(trimmedName)) error = "The product name is missing.";
            else if (trimmedName.Length > 160) error = "The product name is longer than 160 characters.";
            else if (priceError is not null) error = priceError;
            else if (price is < 0) error = "The price is negative.";

            rows.Add(new ParsedImportRow(
                sheet.Name, r, currentSection, trimmedName ?? string.Empty,
                NullIfBlank(urdu), NullIfBlank(description), price, isFormula, candidates, error));
        }
        return null;
    }

    /// <summary>
    /// Layout B heading detection (D-078/F-4): the row is a category heading
    /// when the name text is its only meaningful content — no price (a price
    /// ERROR also disqualifies: the row tried to carry a price and is a broken
    /// product row, not a heading), no Urdu text, no description, no variant
    /// candidate values, and no other cell in the row holding a value of its
    /// own. A heading MERGED across columns still qualifies: the cells inside
    /// its span hold no values of their own, and a mapped cell resolving to
    /// the name cell's merged anchor (the price cell of a heading merged into
    /// the price column, whose "price" text is the heading itself) reads the
    /// heading's own text — its span, not other content.
    /// </summary>
    private static bool IsHeadingRow(
        IXLWorksheet sheet, int rowNumber, int firstColumn, int columnCount,
        IXLCell nameCell, string? trimmedName, decimal? price, string? priceError,
        IXLCell? priceCell, IXLCell? urduCell, string? urdu,
        IXLCell? descCell, string? description, int candidateCount)
    {
        if (string.IsNullOrWhiteSpace(trimmedName)) return false;
        if (price is not null || candidateCount > 0) return false;
        var nameAnchor = AnchorOf(nameCell);
        if (priceError is not null
            && !(priceCell is not null && SameCell(AnchorOf(priceCell), nameAnchor)))
            return false;
        if (!IsBlankOrOwnSpan(urduCell, urdu, nameAnchor)) return false;
        if (!IsBlankOrOwnSpan(descCell, description, nameAnchor)) return false;
        for (var c = firstColumn; c < firstColumn + columnCount; c++)
        {
            var cell = sheet.Cell(rowNumber, c);
            if (SameCell(AnchorOf(cell), nameAnchor)) continue;
            if (HasOwnValue(cell)) return false;
        }
        return true;
    }

    /// <summary>A mapped cell reads blank for heading purposes when its text
    /// is blank — or when the text it shows IS the heading's own, reached
    /// because the cell sits inside the heading's merged span.</summary>
    private static bool IsBlankOrOwnSpan(IXLCell? cell, string? text, IXLCell nameAnchor)
        => string.IsNullOrWhiteSpace(text)
            || (cell is not null && SameCell(AnchorOf(cell), nameAnchor));

    /// <summary>The cell that carries a cell's value: the cell itself, or the
    /// top-left (anchor) cell of its merged range.</summary>
    private static IXLCell AnchorOf(IXLCell cell)
        => cell.IsMerged() ? cell.MergedRange().FirstCell() : cell;

    private static bool SameCell(IXLCell a, IXLCell b)
        => a.Address.RowNumber == b.Address.RowNumber
            && a.Address.ColumnNumber == b.Address.ColumnNumber;

    /// <summary>Whether a cell carries a value of its OWN. A merged range's
    /// non-anchor cells hold none — the value they display is the anchor's —
    /// so a heading merged across a row does not disqualify itself.</summary>
    private static bool HasOwnValue(IXLCell cell)
    {
        var value = cell.Value;
        if (value.IsBlank) return false;
        return value.Type != XLDataType.Text || !string.IsNullOrWhiteSpace(value.GetText());
    }

    /// <summary>Reads a cell's text, resolving merged ranges to their top-left
    /// (anchor) cell — the value visually spans the range from there.</summary>
    private static string? TextOf(IXLCell cell)
    {
        var source = cell.IsMerged() ? cell.MergedRange().FirstCell() : cell;
        if (source.DataType == XLDataType.Number)
            return source.GetDouble().ToString(CultureInfo.InvariantCulture);
        var text = source.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>Reads a cell's number (a formula cell contributes its CACHED
    /// value — ClosedXML never calculates, and neither do we). Non-numeric
    /// text that does not parse reports an error instead of a silent zero.</summary>
    private static decimal? NumberOf(IXLCell cell, out string? error)
    {
        error = null;
        var source = cell.IsMerged() ? cell.MergedRange().FirstCell() : cell;
        if (source.DataType == XLDataType.Number)
            return (decimal)source.GetDouble();
        var text = source.GetString()?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        error = $"The price '{text}' is not a number.";
        return null;
    }

    private static string? NullIfBlank(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
