namespace CoreKit.Catalog.Services;

/// <summary>Tunable Catalogue behaviour, bound from the "Catalog" configuration section.</summary>
public sealed class CatalogOptions
{
    public const string SectionName = "Catalog";

    /// <summary>Maximum number of worksheets allowed in an import workbook.</summary>
    public int MaxSheets { get; set; } = 20;

    /// <summary>Maximum number of rows allowed per worksheet in an import workbook.</summary>
    public int MaxRowsPerSheet { get; set; } = 5000;

    /// <summary>Maximum number of columns allowed per worksheet in an import workbook.</summary>
    public int MaxColumns { get; set; } = 50;

    /// <summary>Maximum number of staged rows allowed per import session.</summary>
    public int MaxStagedRows { get; set; } = 10000;
}
