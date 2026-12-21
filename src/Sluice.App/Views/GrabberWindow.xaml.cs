using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Sluice.Spider;
using System.Net.Http;

namespace Sluice.App.Views;

/// <summary>
/// The site grabber. One window rather than the four-step wizard the original uses: the
/// settings all fit on one screen, and a wizard that makes you click Next three times to
/// change a filter is worse, not more thorough.
/// </summary>
public partial class GrabberWindow : Window
{
    private readonly ObservableCollection<FoundFile> _results = new();
    private CancellationTokenSource? _cts;

    public GrabberWindow()
    {
        InitializeComponent();
        ResultList.ItemsSource = _results;

        try
        {
            if (Clipboard.ContainsText() &&
                Uri.TryCreate(Clipboard.GetText().Trim(), UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                UrlBox.Text = uri.ToString();
            }
        }
        catch { }

        Closed += (_, _) => _cts?.Cancel();
    }

    private void OnTemplateChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TemplateBox.SelectedItem is not ComboBoxItem item || !IsLoaded) return;
        var template = item.Tag as string ?? "all";
        var options = SpiderOptions.Template(UrlBox.Text.Trim(), template);

        TypesBox.Text = string.Join(", ", options.FileTypes);
        DepthBox.Text = options.DepthThisSite.ToString();
        StayOnPathBox.IsChecked = options.StayOnStartPath;
    }

    private SpiderOptions? BuildOptions()
    {
        var url = UrlBox.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            StatusText.Text = "That is not an http or https address.";
            return null;
        }

        var types = TypesBox.Text
            .Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().TrimStart('.').ToLowerInvariant())
            .Where(t => t.Length > 0)
            .ToList();

        var options = new SpiderOptions
        {
            StartUrl = url,
            DepthThisSite = Clamp(DepthBox.Text, 0, 8, 1),
            DepthOtherSites = Clamp(OffsiteDepthBox.Text, 0, 3, 0),
            MaxPages = Clamp(MaxPagesBox.Text, 1, 20000, 500),
            StayOnStartPath = StayOnPathBox.IsChecked == true,
            RespectRobotsTxt = RobotsBox.IsChecked == true,
            UserAgent = App.Config.UserAgent
        };
        options.FileTypes.AddRange(types);
        return options;
    }

    private static int Clamp(string text, int min, int max, int fallback) =>
        int.TryParse(text.Trim(), out int value) ? Math.Clamp(value, min, max) : fallback;

    private async void OnExplore(object sender, RoutedEventArgs e)
    {
        if (_cts is not null)
        {
            _cts.Cancel();
            return;
        }

        var options = BuildOptions();
        if (options is null) return;

        _results.Clear();
        AddButton.IsEnabled = false;
        ExploreButton.Content = "Stop";
        _cts = new CancellationTokenSource();

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            var spider = new SiteSpider(http, options);

            var progress = new Progress<SpiderProgress>(p =>
                StatusText.Text =
                    $"{p.PagesExplored} pages explored, {p.PagesQueued} queued, " +
                    $"{p.FilesFound} files — {Trim(p.CurrentUrl)}");

            var result = await spider.CrawlAsync(progress, _cts.Token);

            foreach (var file in result.Files) _results.Add(file);

            StatusText.Text =
                $"Done: {result.PagesExplored.Count} pages, {result.Files.Count} files" +
                (result.HitPageLimit ? " (stopped at the page limit)" : "") +
                (result.HitFileLimit ? " (stopped at the file limit)" : "");

            AddButton.IsEnabled = _results.Count > 0;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = $"Stopped. {_results.Count} files found so far.";
            AddButton.IsEnabled = _results.Count > 0;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Crawl failed: {ex.Message}";
        }
        finally
        {
            _cts?.Dispose();
            _cts = null;
            ExploreButton.Content = "Explore";
        }
    }

    private static string Trim(string? url) =>
        url is { Length: > 60 } ? "…" + url[^58..] : url ?? "";

    private void OnCheckAll(object sender, RoutedEventArgs e) => SetAll(true);
    private void OnUncheckAll(object sender, RoutedEventArgs e) => SetAll(false);

    private void SetAll(bool value)
    {
        var items = _results.ToList();
        _results.Clear();
        foreach (var item in items)
        {
            item.Checked = value;
            _results.Add(item);
        }
    }

    private void OnAddChecked(object sender, RoutedEventArgs e)
    {
        var chosen = _results.Where(f => f.Checked).ToList();
        if (chosen.Count == 0) return;

        foreach (var file in chosen)
            App.Manager.Add(file.Url, file.FileName, referrer: file.FoundOn, startNow: false);

        StatusText.Text = $"{chosen.Count} files added to the list, not started.";
        App.Main?.Show();
        Close();
    }
}
