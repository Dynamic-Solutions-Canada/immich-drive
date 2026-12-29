using ImmichDrive.Classes;
using ImmichDrive.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using WinUIAppKit.Localization;

namespace ImmichDrive.Controls;

/// <summary>
/// One way to arrange the date folders, as an entry in the Settings page's list: where this month's
/// photos would go, then a description. The folders come first and the descriptions share a column, so
/// the differences between the entries line up.
/// </summary>
internal sealed class FolderArrangementChoice
{
    private const double ColumnGap = 32;

    private readonly TextBlock _folder;
    private readonly TextBlock _description;

    private FolderArrangementChoice(FolderLayout arrangement)
    {
        Arrangement = arrangement;
        _folder = new TextBlock
        {
            Text = $"{DriveFolders.DriveName}\\{DriveFolders.Photos}\\{arrangement.FolderFor(DateTimeOffset.Now)}",
        };
        _description = CreateDescription();

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = ColumnGap };
        row.Children.Add(_folder);
        row.Children.Add(_description);
        Item = new ComboBoxItem { Content = row };
        Relabel();
    }

    /// <summary>The arrangement this entry stands for.</summary>
    public FolderLayout Arrangement { get; }

    /// <summary>The entry to put in the list.</summary>
    public ComboBoxItem Item { get; }

    /// <summary>
    /// Every arrangement, in the order they are listed. A year folder has no month in its name, so there
    /// is one entry for it.
    /// </summary>
    public static FolderArrangementChoice[] CreateAll()
    {
        FolderArrangementChoice[] choices =
        [
            new(new FolderLayout(FolderOrganization.YearAndMonth, ShowMonthNames: true)),
            new(new FolderLayout(FolderOrganization.YearAndMonth, ShowMonthNames: false)),
            new(new FolderLayout(FolderOrganization.Month, ShowMonthNames: true)),
            new(new FolderLayout(FolderOrganization.Month, ShowMonthNames: false)),
            new(new FolderLayout(FolderOrganization.Year, ShowMonthNames: true)),
        ];
        AlignDescriptions(choices);
        return choices;
    }

    /// <summary>True when this entry is what the settings say. The month names setting doesn't matter for year folders.</summary>
    public bool Matches(FolderOrganization organization, bool showMonthNames) =>
        Arrangement.Organization == organization &&
        (organization == FolderOrganization.Year || Arrangement.ShowMonthNames == showMonthNames);

    /// <summary>
    /// Shows the description in the current language. The closed list shows these same text blocks, so it
    /// changes too. The folder is the same in every language (docs/localization.md).
    /// </summary>
    public void Relabel()
    {
        _description.Text = Describe(Arrangement);

        // An entry made of several text blocks has no name of its own for screen readers (UI-14).
        AutomationProperties.SetName(Item, $"{_folder.Text}, {_description.Text}");
    }

    /// <summary>
    /// The description's text block, in the secondary colour. In high contrast it keeps the entry's own
    /// colour instead: Windows fills the chosen entry with the highlight colour there and recolours only
    /// text without a colour of its own.
    /// </summary>
    private static TextBlock CreateDescription()
    {
        if (new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
        {
            return new TextBlock();
        }

        var description = SecondaryText.Create("");
        description.TextWrapping = TextWrapping.NoWrap;
        return description;
    }

    /// <summary>Gives every folder the width of the widest, so the descriptions start at the same place.</summary>
    private static void AlignDescriptions(FolderArrangementChoice[] choices)
    {
        double widest = 0;
        foreach (var choice in choices)
        {
            choice._folder.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            widest = Math.Max(widest, choice._folder.DesiredSize.Width);
        }

        foreach (var choice in choices)
        {
            choice._folder.MinWidth = widest;
        }
    }

    private static string Describe(FolderLayout arrangement) => arrangement switch
    {
        { Organization: FolderOrganization.Year } => UiText.Get("settings.folders-year"),
        { Organization: FolderOrganization.Month, ShowMonthNames: true } => UiText.Get("settings.folders-month-name"),
        { Organization: FolderOrganization.Month } => UiText.Get("settings.folders-month-number"),
        { ShowMonthNames: true } => UiText.Get("settings.folders-year-month-name"),
        _ => UiText.Get("settings.folders-year-month-number"),
    };
}
