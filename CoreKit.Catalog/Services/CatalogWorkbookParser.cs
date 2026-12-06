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
            var name = headerRow >= 0 ? TextOf(sheet.Cell(r, nameCol)) : TextOf(sheet.Cell(r, firstColumn));
            var priceCell = headerRow >= 0
                ? (priceCol > 0 ? sheet.Cell(r, priceCol) : null)
                : sheet.Cell(r, firstColumn + 1);
            string? priceError = null;
            var price = priceCell is null ? null : NumberOf(priceCell, out priceError);
            var isFormula = priceCell?.HasFormula ?? false;
            var urdu = headerRow >= 0 && urduCol > 0 ? TextOf(sheet.Cell(r, urduCol))
                : null;
            var description = headerRow >= 0
                ? (descCol > 0 ? TextOf(sheet.Cell(r, descCol)) : null)
                : TextOf(sheet.Cell(r, firstColumn + 2));
            if (headerRow >= 0 && sectionCol > 0)
            {
                var section = TextOf(sheet.Cell(r, sectionCol));
                if (!string.IsNullOrWhiteSpace(section)) currentSection = section.Trim();
            }

            var candidates = new List<CatalogImportVariantCandidateDto>();
            foreach (var (column, header) in candidateCols)
            {
                var value = NumberOf(sheet.Cell(r, column), out _);
                if (value is not null) candidates.Add(new CatalogImportVariantCandidateDto(header, value));
            }

            var trimmedName = name?.Trim();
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
