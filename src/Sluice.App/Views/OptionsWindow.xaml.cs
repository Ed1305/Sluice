using System.Windows;
using Store = Sluice.Store;
using System.IO;

namespace Sluice.App.Views;

public partial class OptionsWindow : Window
{
    public OptionsWindow()
    {
        InitializeComponent();
        var config = App.Config;

        FolderBox.Text = config.DefaultSaveFolder;
        StartWithWindowsBox.IsChecked = config.StartWithWindows;
        MinimiseToTrayBox.IsChecked = config.MinimiseToTray;
        DarkThemeBox.IsChecked = config.Theme == "dark";

        MaxConnectionsBox.Text = config.MaxConnections.ToString();
        MaxConcurrentBox.Text = config.MaxConcurrentDownloads.ToString();
        SpeedLimitBox.Text = ((config.SpeedLimitBytesPerSecond ?? 0) / 1024).ToString();

        ShowFileInfoBox.IsChecked = config.ShowFileInfoDialog;
        ShowCompleteBox.IsChecked = config.ShowCompleteDialog;
        UserAgentBox.Text = config.UserAgent;

        var found = Services.BrowserSetup.Targets
            .Where(Services.BrowserSetup.IsInstalled)
            .Select(t => t.Name)
            .ToList();
        BrowserStatusText.Text = found.Count > 0
            ? "Found: " + string.Join(", ", found)
            : "No browsers detected on this machine.";

        AboutText.Text = Branding.AboutLine;
        CatalogPathText.Text = "Catalog: " + Store.JsonDownloadStore.DefaultPath();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var config = App.Config;

        var folder = FolderBox.Text.Trim();
        if (folder.Length > 0)
        {
            try
            {
                Directory.CreateDirectory(folder);
                config.DefaultSaveFolder = folder;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"That folder cannot be used:\n\n{ex.Message}",
                    Branding.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        config.StartWithWindows = StartWithWindowsBox.IsChecked == true;
        config.MinimiseToTray = MinimiseToTrayBox.IsChecked == true;

        var theme = DarkThemeBox.IsChecked == true ? "dark" : "light";
        if (theme != config.Theme)
        {
            config.Theme = theme;
            App.ApplyTheme(theme);
        }

        if (int.TryParse(MaxConnectionsBox.Text.Trim(), out int connections))
            config.MaxConnections = connections;
        if (int.TryParse(MaxConcurrentBox.Text.Trim(), out int concurrent))
            config.MaxConcurrentDownloads = concurrent;
        if (long.TryParse(SpeedLimitBox.Text.Trim(), out long limitKb))
            config.SpeedLimitBytesPerSecond = limitKb > 0 ? limitKb * 1024 : null;

        config.ShowFileInfoDialog = ShowFileInfoBox.IsChecked == true;
        config.ShowCompleteDialog = ShowCompleteBox.IsChecked == true;
        if (UserAgentBox.Text.Trim() is { Length: > 0 } agent) config.UserAgent = agent;

        Close();
    }

    private void OnConnectBrowsers(object sender, RoutedEventArgs e)
    {
        new ConnectBrowsersWindow { Owner = this }.ShowDialog();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose the default download folder",
            InitialDirectory = FolderBox.Text
        };
        if (dialog.ShowDialog() == true) FolderBox.Text = dialog.FolderName;
    }
}
