using System.Windows;
using Sluice.App.Services;
using System.IO;

namespace Sluice.App.Views;

public partial class ConnectBrowsersWindow : Window
{
    private sealed record Row(string Browser, string Status);

    public ConnectBrowsersWindow()
    {
        InitializeComponent();
        FolderBox.Text = BrowserSetup.ExtensionFolder;
        ShowDetected();
    }

    private void ShowDetected()
    {
        ResultList.ItemsSource = BrowserSetup.Targets
            .Select(t => new Row(t.Name,
                BrowserSetup.IsInstalled(t) ? "Found — not connected yet" : "Not installed"))
            .ToList();
    }

    private void OnConnect(object sender, RoutedEventArgs e)
    {
        var results = BrowserSetup.ConnectAll();

        ResultList.ItemsSource = results
            .Select(r => new Row(r.Browser,
                !r.Installed ? "Not installed"
                : r.Connected ? "Connected"
                : $"Could not connect — {r.Problem}"))
            .ToList();

        int connected = results.Count(r => r.Connected);
        if (connected == 0)
        {
            MessageBox.Show(
                "No browsers were connected. If none are listed as installed, Sluice could " +
                "not find them in the registry — you can still register the host by hand.",
                Branding.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        var folder = BrowserSetup.ExtensionFolder;
        if (Directory.Exists(folder)) App.OpenInExplorer(folder);
        else
            MessageBox.Show(
                $"The extension folder is not there:\n\n{folder}\n\n" +
                "It ships with the installer; in a dev build, point the browser at " +
                "src\\Sluice.Extension instead.",
                Branding.Name, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
