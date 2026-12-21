using System.Windows;
using Sluice.App.Controls;
using Sluice.Store;

namespace Sluice.App.Views;

public partial class DownloadCompleteWindow : Window
{
    private readonly DownloadRecord _record;

    public DownloadCompleteWindow(DownloadRecord record)
    {
        InitializeComponent();
        _record = record;

        FileNameText.Text = record.FileName;
        var elapsed = record.CompletedAt - record.StartedAt;
        DetailText.Text = elapsed is TimeSpan span
            ? $"{Humanise.Bytes(record.ReceivedBytes)} in {Humanise.Duration(span)} — {record.SaveFolder}"
            : $"{Humanise.Bytes(record.ReceivedBytes)} — {record.SaveFolder}";
    }

    private void Finish()
    {
        if (DontShowAgain.IsChecked == true) App.Config.ShowCompleteDialog = false;
        Close();
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        App.OpenFile(_record.FullPath);
        Finish();
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        App.OpenInExplorer(_record.FullPath);
        Finish();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Finish();
}
