using ImmichDrive.Classes;
using ImmichDrive.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using WinUIAppKit.Localization;

namespace ImmichDrive.Pages;

/// <summary>
/// The Connection page's optional client certificate (mTLS) picker. It lists usable certificates
/// from Current User > Personal and refuses, without saving, one whose key would ask for a password,
/// PIN or confirmation (see <see cref="ClientCertificateKeyCheck"/>).
/// </summary>
public sealed partial class ConnectionPage
{
    /// <summary>One entry in the picker; the item's label is rebuilt from this on a language change.</summary>
    /// <param name="Thumbprint">The thumbprint to save; empty for "None".</param>
    /// <param name="Choice">The listed certificate, or null for "None" and for a saved one that is gone.</param>
    private sealed record CertificateOption(string Thumbprint, ClientCertificates.Choice? Choice);

    /// <summary>The item to go back to when a newly picked certificate is refused.</summary>
    private ComboBoxItem? _acceptedCertificateItem;

    /// <summary>True while the list is rebuilt, so programmatic selection is not treated as a pick.</summary>
    private bool _loadingCertificates;

    /// <summary>Counts picks, so the result of an older key check that finishes late is ignored.</summary>
    private int _certificateCheck;

    /// <summary>The thumbprint of the selected entry, or empty for none.</summary>
    private string SelectedCertificateThumbprint =>
        (CertificateCombo.SelectedItem as ComboBoxItem)?.Tag is CertificateOption option ? option.Thumbprint : "";

    /// <summary>
    /// Rebuilds the list and selects <paramref name="selected"/>. A saved certificate that is no longer
    /// listed (removed, expired, renewed) stays selected as a "not found" entry rather than silently
    /// becoming None, so connecting fails visibly instead of going out without the certificate.
    /// </summary>
    private void LoadCertificates(string selected)
    {
        _loadingCertificates = true;
        try
        {
            CertificateCombo.Items.Clear();
            var none = AddCertificateItem(new CertificateOption("", null));
            CertificateCombo.SelectedItem = none;

            foreach (var item in ListCertificateOptions().Select(AddCertificateItem))
            {
                var option = (CertificateOption)item.Tag;
                if (option.Thumbprint.Equals(selected, StringComparison.OrdinalIgnoreCase))
                {
                    CertificateCombo.SelectedItem = item;
                }
            }

            if (!string.IsNullOrEmpty(selected) && ReferenceEquals(CertificateCombo.SelectedItem, none))
            {
                CertificateCombo.SelectedItem = AddCertificateItem(new CertificateOption(selected, null));
            }

            _acceptedCertificateItem = CertificateCombo.SelectedItem as ComboBoxItem;
        }
        finally
        {
            _loadingCertificates = false;
        }
    }

    /// <summary>The listed certificates, or none (with an explanation in the result bar) when the store cannot be read.</summary>
    private IEnumerable<CertificateOption> ListCertificateOptions()
    {
        try
        {
            return ClientCertificates.ListAvailable().Select(c => new CertificateOption(c.Thumbprint, c)).ToList();
        }
        catch (Exception)
        {
            ShowResult(InfoBarSeverity.Error, "connection.certificate-list-failed-title",
                new LocalizedMessage("connection.certificate-list-failed"));
            return [];
        }
    }

    private ComboBoxItem AddCertificateItem(CertificateOption option)
    {
        var item = new ComboBoxItem { Tag = option, Content = CertificateLabel(option) };
        CertificateCombo.Items.Add(item);
        return item;
    }

    /// <summary>Relabels the picker's entries in the current language.</summary>
    private void RelabelCertificates()
    {
        foreach (var item in CertificateCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag is CertificateOption option)
            {
                item.Content = CertificateLabel(option);
            }
        }
    }

    /// <summary>
    /// An entry's label: the certificate's name, expiry date (in the Windows region's format) and the
    /// end of its thumbprint, which tells apart renewed copies with the same name.
    /// </summary>
    private static string CertificateLabel(CertificateOption option)
    {
        if (option.Choice is { } choice)
        {
            return UiText.Format("connection.certificate-item",
                ("name", choice.Name),
                ("date", DriveStatusText.ShortDate(choice.NotAfter)),
                ("thumbprint", choice.Thumbprint[^8..]));
        }

        return UiText.Get(option.Thumbprint.Length == 0 ? "connection.certificate-none" : "connection.certificate-missing");
    }

    private void RefreshCertificates_Click(object sender, RoutedEventArgs e) =>
        LoadCertificates(SelectedCertificateThumbprint);

    /// <summary>
    /// Checks a newly picked certificate's key. One that prompts or cannot be used is explained in
    /// the result bar and the previous choice comes back, so it is never saved. Test and Connect are
    /// disabled meanwhile, since they save the selection.
    /// </summary>
    private async void CertificateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCertificates || CertificateCombo.SelectedItem is not ComboBoxItem { Tag: CertificateOption option } item)
        {
            return;
        }

        int check = ++_certificateCheck;
        if (option.Choice is null)
        {
            // None, or the saved certificate that is gone: nothing to check.
            SetCertificateCheckRunning(false);
            AcceptCertificate(item);
            return;
        }

        SetCertificateCheckRunning(true);
        try
        {
            var access = await CheckCertificateKey(option.Thumbprint);
            if (check != _certificateCheck)
            {
                return;   // the user picked again meanwhile
            }

            if (access == ClientCertificateKeyCheck.KeyAccess.Silent)
            {
                AcceptCertificate(item);
                return;
            }

            bool prompts = access == ClientCertificateKeyCheck.KeyAccess.Prompts;
            ShowResult(InfoBarSeverity.Error,
                prompts ? "connection.certificate-protected-title" : "connection.certificate-unusable-title",
                new LocalizedMessage(prompts ? "connection.certificate-protected" : "connection.certificate-unusable"));
            RevertCertificate();
        }
        finally
        {
            if (check == _certificateCheck)
            {
                SetCertificateCheckRunning(false);
            }
        }
    }

    /// <summary>Loads the certificate and checks its key off the UI thread; a vanished certificate is unusable.</summary>
    private static Task<ClientCertificateKeyCheck.KeyAccess> CheckCertificateKey(string thumbprint) => Task.Run(() =>
    {
        try
        {
            using var certificate = ClientCertificates.Load(thumbprint);
            return ClientCertificateKeyCheck.Check(certificate);
        }
        catch (ClientCertificateException)
        {
            return ClientCertificateKeyCheck.KeyAccess.Unusable;
        }
    });

    /// <summary>Makes the entry the one to return to, and clears an earlier refusal from the result bar.</summary>
    private void AcceptCertificate(ComboBoxItem item)
    {
        _acceptedCertificateItem = item;
        if (_resultTitleKey is "connection.certificate-protected-title" or "connection.certificate-unusable-title")
        {
            _resultTitleKey = null;
            ResultBar.IsOpen = false;
        }
    }

    /// <summary>Selects the last accepted entry again without treating it as a new pick.</summary>
    private void RevertCertificate()
    {
        _loadingCertificates = true;
        try
        {
            CertificateCombo.SelectedItem = _acceptedCertificateItem ?? CertificateCombo.Items.FirstOrDefault();
        }
        finally
        {
            _loadingCertificates = false;
        }
    }

    private void SetCertificateCheckRunning(bool running)
    {
        Busy.IsActive = running;
        TestButton.IsEnabled = !running;
        ConnectButton.IsEnabled = !running;
    }
}
