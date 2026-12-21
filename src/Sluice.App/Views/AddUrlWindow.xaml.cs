using System.Windows;
using System.IO;

namespace Sluice.App.Views;

public partial class AddUrlWindow : Window
{
    public AddUrlWindow()
    {
        InitializeComponent();
        FolderBox.Text = App.Config.DefaultSaveFolder;

        // Pre-fill from the clipboard when it holds a URL: it almost always does when
        // somebody opens this dialog.
        try
        {
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText().Trim();
                if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    UrlBox.Text = text;
                }
            }
        }
        catch { /* the clipboard can be locked by another process */ }

        Loaded += (_, _) => { UrlBox.Focus(); UrlBox.SelectAll(); };
    }

    private bool TryAdd(bool startNow)
    {
        var url = UrlBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            ErrorText.Text = "That is not an http or https address.";
            return false;
        }

        var folder = FolderBox.Text.Trim();
        if (folder.Length == 0) folder = App.Config.DefaultSaveFolder;

        try { Directory.CreateDirectory(folder); }
        catch (Exception ex)
        {
            ErrorText.Text = $"Cannot write to that folder: {ex.Message}";
            return false;
        }

        var record = App.Manager.Add(url, saveFolder: folder, startNow: startNow);
        if (DescriptionBox.Text.Trim() is { Length: > 0 } description)
            record.Description = description;

        return true;
    }

    private void OnStart(object sender, RoutedEventArgs e)
    {
        if (TryAdd(startNow: true)) Close();
    }

    private void OnLater(object sender, RoutedEventArgs e)
    {
        if (TryAdd(startNow: false)) Close();
    }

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
