using System.Globalization;
using System.Text.RegularExpressions;

namespace ImmichDrive.Services;

/// <summary>
/// How the date folders in <c>Photos</c> and in each partner's folder are arranged. Saved in
/// settings.json by number, so the values never change.
/// </summary>
public enum FolderOrganization
{
    /// <summary>A folder per year holding one per month: <c>2026\12 - December</c>.</summary>
    YearAndMonth = 0,

    /// <summary>One folder per month, side by side: <c>2026-12 December</c>.</summary>
    Month = 1,

    /// <summary>One folder per year, without months: <c>2026</c>.</summary>
    Year = 2,
}

/// <summary>
/// Names the date folders. Every name starts with its number, so folders sort by date, and month names
/// are English in every interface language (docs/localization.md). Paths use backslashes, as
/// <see cref="AssetIndex"/> stores them. WinUI-free and NLog-free, so the portable harness can run it.
/// </summary>
/// <param name="Organization">How the folders are nested.</param>
/// <param name="ShowMonthNames">Adds the month's name after its number. No effect on year folders.</param>
public readonly partial record struct FolderLayout(FolderOrganization Organization, bool ShowMonthNames)
{
    /// <summary>
    /// The folder for a month, relative to the folder being organized. Takes the timeline bucket's own
    /// date: a local-time conversion can roll the month backwards for negative UTC offsets.
    /// </summary>
    public string FolderFor(DateTimeOffset month) => Organization switch
    {
        FolderOrganization.Month => Format(month, ShowMonthNames ? "yyyy-MM MMMM" : "yyyy-MM"),
        FolderOrganization.Year => Format(month, "yyyy"),
        _ => Format(month, "yyyy") + "\\" + Format(month, ShowMonthNames ? "MM - MMMM" : "MM"),
    };

    /// <summary>
    /// Every folder that can hold exactly one month's photos, under any choice of settings. A month
    /// found under one of the other names can be moved whole when the settings change.
    /// </summary>
    public static IEnumerable<string> SingleMonthFolders(DateTimeOffset month) =>
        from organization in new[] { FolderOrganization.Month, FolderOrganization.YearAndMonth }
        from showMonthNames in new[] { true, false }
        select new FolderLayout(organization, showMonthNames).FolderFor(month);

    /// <summary>True for a name this app gives a folder directly inside an organized folder.</summary>
    public static bool IsDateFolderName(string name) => DateFolderName().IsMatch(name);

    /// <summary>True for a name this app gives a month folder inside a year folder.</summary>
    public static bool IsMonthInYearName(string name) => MonthInYearName().IsMatch(name);

    private static string Format(DateTimeOffset month, string format) =>
        month.ToString(format, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"^\d{4}(-\d{2}( [A-Z][a-z]+)?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex DateFolderName();

    [GeneratedRegex(@"^\d{2}( - [A-Z][a-z]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex MonthInYearName();
}
