using ImmichDrive.Classes.Settings;
using ImmichDrive.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIAppKit.Localization;

namespace ImmichDrive.Controls;

/// <summary>
/// Asks for the Immich permissions the API key lacks, naming what each one is for. A key can only be
/// changed in Immich, so it links to the page that does it and offers to check again. Closing it is
/// remembered for the permissions it named, since leaving some out can be on purpose.
/// </summary>
public sealed partial class MissingPermissionsNotice : UserControl
{
    /// <summary>The permissions in the notice now, which closing it dismisses.</summary>
    private IReadOnlyList<KeyPermissions.Need> _shown = [];

    public MissingPermissionsNotice()
    {
        InitializeComponent();
        Loaded += (s, e) =>
        {
            DriveManager.Current.StatusChanged += OnStatusChanged;
            UiText.Changed += UpdateUi;
            UpdateUi();
        };
        Unloaded += (s, e) =>
        {
            DriveManager.Current.StatusChanged -= OnStatusChanged;
            UiText.Changed -= UpdateUi;
        };
    }

    private void OnStatusChanged() => DispatcherQueue.TryEnqueue(UpdateUi);

    private void UpdateUi()
    {
        var drive = DriveManager.Current;
        CheckButton.IsEnabled = drive.Status == DriveStatus.Online;

        // While a sync is asking again, keep showing what was known instead of flickering.
        if (drive.Status == DriveStatus.Connecting || drive.IsPopulating)
        {
            return;
        }

        _shown = drive.MissingPermissions;
        bool open = KeyPermissions.AnyNew(_shown, SettingsManager.Current.DismissedPermissions);
        Bar.Title = UiText.Get("permission.title");
        Bar.Message = UiText.Get("permission.intro") + "\n\n" +
            string.Join("\n", _shown.Select(need => $"{need.Permission}: {UiText.Get(need.TextKey)}"));
        Bar.IsOpen = open;
        Visibility = open ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    private async void OpenImmich_Click(object sender, RoutedEventArgs e)
    {
        string server = SettingsManager.Current.ServerUrl.Trim().TrimEnd('/');
        if (server.EndsWith("/api", StringComparison.OrdinalIgnoreCase))
        {
            server = server[..^4];
        }

        // Immich opens the API Keys section of the account settings from this address.
        if (Uri.TryCreate(server + "/user-settings?isOpen=api-keys", UriKind.Absolute, out var page) &&
            (page.Scheme == Uri.UriSchemeHttps || page.Scheme == Uri.UriSchemeHttp))
        {
            await global::Windows.System.Launcher.LaunchUriAsync(page);
        }
    }

    /// <summary>Reconnects, which asks for everything again and retries files waiting in Upload.</summary>
    private void Check_Click(object sender, RoutedEventArgs e) => _ = DriveManager.Current.ConnectAsync();

    private void Bar_CloseButtonClick(InfoBar sender, object args)
    {
        var settings = SettingsManager.Current;
        settings.DismissedPermissions = KeyPermissions.Dismiss(_shown, settings.DismissedPermissions);
        SettingsManager.SaveSettings();
        UpdateUi();
    }
}
