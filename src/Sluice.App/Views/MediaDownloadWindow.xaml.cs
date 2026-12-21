using System.IO;
using System.Windows;
using Sluice.App.Controls;
using Sluice.Ipc;
using Media = Sluice.Media;
using System.Net.Http;

namespace Sluice.App.Views;

public partial class MediaDownloadWindow : Window
{
    private readonly AddDownloadMessage _message;
    private Media.MediaManifest? _manifest;
    private readonly CancellationTokenSource _cts = new();

    private sealed record QualityRow(string Label, string Detail, string Size, Media.MediaVariant Variant);

    public MediaDownloadWindow(AddDownloadMessage message)
    {
        InitializeComponent();
        _message = message;

        TitleText.Text = string.IsNullOrWhiteSpace(message.Title) ? "Detected video" : message.Title;
        SourceText.Text = message.Url;
        SourceText.ToolTip = message.Url;
        FolderBox.Text = App.Config.DefaultSaveFolder;

        Loaded += async (_, _) => await InspectAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    private Media.RequestContext Context => Media.RequestContext.ForStream(
        _message.Url, _message.Referrer, _message.UserAgent, _message.Cookies, _message.Headers);

    private async Task InspectAsync()
    {
        try
        {
            // Read the manifest the way the page's player did, or hosts that check who is
            // asking answer 403/404.
            _manifest = await App.Media.InspectAsync(_message.Url, Context, _message.Companions, _cts.Token);

            if (_manifest.IsLive)
            {
                ShowError("Live stream",
                    "This is a live stream with no end, so there is nothing fixed to download. " +
                    "Sluice does not record live streams.");
                return;
            }

            var qualities = Media.StreamSelector.OfferedQualities(_manifest);
            if (qualities.Count == 0)
            {
                ShowError("Nothing to download",
                    "That manifest did not contain any video renditions Sluice can read.");
                return;
            }

            var rows = qualities.Select(variant =>
            {
                var choice = Media.StreamSelector.Pair(_manifest, variant);
                var detail = new List<string>();
                if (variant.Codecs is { Length: > 0 } codecs) detail.Add(codecs.Split(',')[0]);
                if (variant.FrameRate is > 0) detail.Add($"{Math.Round(variant.FrameRate.Value)} fps");
                if (choice.NeedsMux) detail.Add("video + audio");

                var size = variant.Bandwidth is long bandwidth && _manifest.TotalDuration is double seconds
                    ? "~" + Humanise.Bytes((long)(bandwidth / 8 * seconds))
                    : "";

                return new QualityRow(variant.QualityLabel, string.Join("  ·  ", detail), size, variant);
            }).ToList();

            QualityList.ItemsSource = rows;
            QualityList.SelectedIndex = 0;

            MuxNote.Text = rows.Any(r => Media.StreamSelector.Pair(_manifest, r.Variant).NeedsMux)
                ? Media.Ffmpeg.Locate() is null
                    ? "This video keeps picture and sound in separate streams. ffmpeg is needed to " +
                      "join them, and was not found — Sluice will offer to fetch it."
                    : "Picture and sound are separate streams and will be joined after download."
                : "";

            BusyPanel.Visibility = Visibility.Collapsed;
            QualityPanel.Visibility = Visibility.Visible;
            DownloadButton.IsEnabled = true;
        }
        catch (OperationCanceledException) { }
        catch (Media.ProtectedContentException ex)
        {
            ShowError("Protected by DRM", ex.Message);
        }
        catch (InvalidDataException ex) when (ex.Message == Media.StreamAssembler.SoundOnlyMessage)
        {
            ShowError("Only the sound was found", ex.Message);
        }
        catch (Exception ex)
        {
            ShowError("Could not read that stream", ex.Message);
        }
    }

    private void ShowError(string title, string detail)
    {
        BusyPanel.Visibility = Visibility.Collapsed;
        QualityPanel.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Visible;
        ErrorTitle.Text = title;
        ErrorText.Text = detail;
        DownloadButton.IsEnabled = false;
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (_manifest is null || QualityList.SelectedItem is not QualityRow row) return;

        var choice = Media.StreamSelector.Pair(_manifest, row.Variant);
        if (Media.Ffmpeg.Locate() is null)
        {
            if (choice.NeedsMux)
            {
                // Separate picture and sound cannot be joined without it.
                if (!await EnsureFfmpegAsync(needed: true)) return;
            }
            else if (_manifest.Kind != Media.ManifestKind.ProgressiveFile)
            {
                // A streamed video can be saved without ffmpeg, but only as a .ts file, which
                // some Windows players open as sound with no picture. Offer it; go on either way.
                await EnsureFfmpegAsync(needed: false);
            }
        }

        var folder = FolderBox.Text.Trim();
        if (folder.Length == 0) folder = App.Config.DefaultSaveFolder;

        App.Media.Start(
            _message.Url, row.Variant,
            string.IsNullOrWhiteSpace(_message.Title) ? null : _message.Title,
            _message.Referrer, folder, context: Context, companions: _message.Companions);

        App.Main?.Show();
        Close();
    }

    /// <summary>
    /// ffmpeg is never fetched silently: joining streams needs it, so the user is asked
    /// before anything is downloaded on their behalf.
    /// </summary>
    private async Task<bool> EnsureFfmpegAsync(bool needed)
    {
        var why = needed
            ? "This video stores its picture and sound separately, so they have to be joined " +
              "with ffmpeg"
            : "Sluice uses ffmpeg to turn a streamed video into an MP4 that plays everywhere. " +
              "Without it the video is saved as a .ts file, which some Windows players open " +
              "with sound but no picture (VLC plays it fine). ffmpeg is";
        var answer = MessageBox.Show(
            why + " — about 80 MB, downloaded once into Sluice's own folder.\n\n" +
            "Download it now?",
            Branding.Name, MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes) return false;

        DownloadButton.IsEnabled = false;
        DownloadButton.Content = "Getting ffmpeg…";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
            await Media.Ffmpeg.AcquireAsync(http, null, _cts.Token);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not fetch ffmpeg:\n\n{ex.Message}\n\nInstall it yourself and make sure " +
                "it is on PATH, then try again.",
                Branding.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        finally
        {
            DownloadButton.Content = "Download";
            DownloadButton.IsEnabled = true;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where to save this video",
            InitialDirectory = FolderBox.Text
        };
        if (dialog.ShowDialog() == true) FolderBox.Text = dialog.FolderName;
    }
}
