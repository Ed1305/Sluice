using System.Windows;
using Sluice.App.ViewModels;

namespace Sluice.App.Views;

public partial class ProgressWindow : Window
{
    private readonly DownloadItemViewModel _item;

    public ProgressWindow(DownloadItemViewModel item)
    {
        InitializeComponent();
        _item = item;
        DataContext = item;

        FileNameText.Text = item.FileName;
        UrlText.Text = item.Url;
        UrlText.ToolTip = item.Url;
        Title = $"{item.FileName} — {Branding.Name}";
    }

    private void OnPause(object sender, RoutedEventArgs e) => App.Manager.Pause(_item.Id);
    private void OnResume(object sender, RoutedEventArgs e) => App.Manager.Start(_item.Id);
    private void OnOpenFolder(object sender, RoutedEventArgs e) => App.OpenInExplorer(_item.FullPath);
    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
