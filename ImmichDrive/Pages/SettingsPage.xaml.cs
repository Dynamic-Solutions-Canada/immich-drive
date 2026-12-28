using ImmichDrive.Classes.Settings;
using ImmichDrive.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIAppKit.Localization;
using WinUIAppKit.Windowing;

namespace ImmichDrive.Pages;

/// <summary>
/// App-wide settings (the shell's built-in Settings item), from the kit's shared rows (UI-4): start
/// with Windows, language and theme. Every edit applies and saves at once. Start with Windows is
/// Windows' own state (TRAY-10), so the row reads and changes it through the app's
/// <c>StartupRegistration</c> and nothing is saved here for it. The Folders card is this app's own.
/// </summary>
public sealed partial class SettingsPage : Page
{
    /// <summary>True while code sets the folder controls, so their events don't count as the user's.</summary>
    private bool _showingFolders;

    public SettingsPage()
    {
        InitializeComponent();

        StartupRow.Registration = MainWindow.Startup;
        LanguageRow.ChoiceChanged += identity =>
        {
            SettingsManager.Current.Language = identity;
            SettingsManager.SaveSettings();
        };
        ThemeRow.ChoiceChanged += choice =>
        {
            SettingsManager.Current.AppTheme = (int)choice;
            SettingsManager.SaveSettings();
        };

        // Reset settings (CONF-4): the kit's row asks first and runs this app's reset, which keeps the
        // drive and its connection (SettingsManager.ResetSettings); reopening the page shows the defaults.
        ResetRow.Window = SettingsWindow.GetCurrent();
        ResetRow.ResetAsync = () =>
        {
            SettingsManager.ResetSettings();
            return Task.CompletedTask;
        };
        ResetRow.KeptNote = () => UiText.Get("settings.reset-kept");
        ResetRow.ResetCompleted += () => Frame?.Navigate(typeof(SettingsPage));

        // Shown once, on the launch that found the settings file unreadable (CONF-2, UI-15).
        NoticeHost.Content = App.TakeResetNotice();

        ShowFolders();
        Loaded += (_, _) => UiText.Changed += ShowExample;
        Unloaded += (_, _) => UiText.Changed -= ShowExample;
    }

    /// <summary>Sets the folder controls to what is saved.</summary>
    private void ShowFolders()
    {
        var settings = SettingsManager.Current;
        _showingFolders = true;
        OrganizeCombo.SelectedIndex = (int)settings.FolderOrganization;
        MonthNamesSwitch.IsOn = settings.ShowMonthNames;
        MonthNamesSwitch.IsEnabled = settings.FolderOrganization != FolderOrganization.Year;
        ExploreSwitch.IsOn = settings.ShowExplore;
        _showingFolders = false;
        ShowExample();
    }

    /// <summary>The choice in the controls, which may not be saved yet.</summary>
    private FolderLayout ChosenLayout => new((FolderOrganization)OrganizeCombo.SelectedIndex, MonthNamesSwitch.IsOn);

    /// <summary>Shows where this month's photos go with the choice in the controls.</summary>
    private void ShowExample() =>
        FolderExample.Text = UiText.Format("settings.folders-example",
            ("folder", $"{DriveFolders.Photos}\\{ChosenLayout.FolderFor(DateTimeOffset.Now)}"));

    /// <summary>
    /// Another arrangement for the date folders. Asks first when there is a drive, because its folders
    /// move and shortcuts to them break; saying no puts the controls back.
    /// </summary>
    private async void Folders_Changed(object sender, RoutedEventArgs e)
    {
        // SelectedIndex is -1 while the page loads.
        if (_showingFolders || OrganizeCombo.SelectedIndex < 0)
        {
            return;
        }

        var layout = ChosenLayout;
        var settings = SettingsManager.Current;
        if (layout == new FolderLayout(settings.FolderOrganization, settings.ShowMonthNames))
        {
            return;
        }

        ShowExample();
        if (settings.Connected && !await ConfirmMoveAsync())
        {
            ShowFolders();
            return;
        }

        settings.FolderOrganization = layout.Organization;
        settings.ShowMonthNames = layout.ShowMonthNames;
        SettingsManager.SaveSettings();
        ShowFolders();
        DriveManager.Current.Refresh();
    }

    private static async Task<bool> ConfirmMoveAsync() =>
        SettingsWindow.GetCurrent() is { } window &&
        await ConfirmDialog.ConfirmAsync(window, UiText.Get("settings.folders-move-title"),
            UiText.Get("settings.folders-move-body"), UiText.Get("settings.folders-move-confirm"));

    private void ExploreSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (_showingFolders || ExploreSwitch.IsOn == SettingsManager.Current.ShowExplore)
        {
            return;
        }

        SettingsManager.Current.ShowExplore = ExploreSwitch.IsOn;
        SettingsManager.SaveSettings();
        DriveManager.Current.Refresh();
    }
}
