using System.Windows;
using Sluice.App.Controls;
using Sluice.Ipc;
using Engine = Sluice.Engine;

namespace Sluice.App.Views;

/// <summary>
/// Shown when the browser extension hands a download over, so the user keeps the final say
/// on the name and location before anything is written.
/// </summary>
public partial class DownloadFileInfoWindow : Window
{
    private readonly AddDownloadMessage _message;

    public DownloadFileInfoWindow(AddDownloadMessage message)
    {
        InitializeComponent();
        _message = message;

        var suggested = message.FileName is { Length: > 0 }
            ? message.FileName
            : Engine.FileNames.FromUrl(message.Url);

        FileNameBox.Text = Engine.FileNames.Sanitize(suggested);
        UrlText.Text = message.Url;
        UrlText.ToolTip = message.Url;
        FolderBox.Text = App.Config.DefaultSaveFolder;
        SizeText.Text = message.SizeHint is long size
            ? $"About {Humanise.Bytes(size)}"
            : "Size will be known once the transfer starts.";

        Loaded += (_, _) => { FileNameBox.Focus(); FileNameBox.SelectAll(); };
    }

    private void Add(bool startNow)
    {
        var folder = FolderBox.Text.Trim();
        if (folder.Length == 0) folder = App.Config.DefaultSaveFolder;

        App.Manager.Add(
            _message.Url,
            FileNameBox.Text.Trim(),
            _message.Referrer,
            _message.UserAgent,
            _message.Cookies,
            folder,
            startNow,
            _message.Headers);

        App.Main?.Show();
        Close();
    }

    private void OnStart(object sender, RoutedEventArgs e) => Add(startNow: true);
    private void OnLater(object sender, RoutedEventArgs e) => Add(startNow: false);
    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where to save this download",
            InitialDirectory = FolderBox.Text
        };
        if (dialog.ShowDialog() == true) FolderBox.Text = dialog.FolderName;
    }
}
