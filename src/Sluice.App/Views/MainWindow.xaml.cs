using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Sluice.App.Controls;
using Sluice.App.Services;
using Sluice.App.ViewModels;
using Sluice.Store;

namespace Sluice.App.Views;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<DownloadItemViewModel> _items = new();
    private readonly Dictionary<string, DownloadItemViewModel> _byId = new();
    private string? _categoryFilter;          // null = all
    private string? _stateFilter;             // "running" | "complete" | null

    public MainWindow()
    {
        InitializeComponent();
        Title = Branding.WindowTitle;

        DownloadList.ItemsSource = _items;

        foreach (var record in App.Manager.All().OrderByDescending(r => r.CreatedAt))
            Track(record);

        App.Manager.DownloadChanged += OnDownloadChanged;
        App.Manager.ProgressChanged += OnProgressChanged;
        App.Media.DownloadChanged += OnDownloadChanged;
        App.Media.ProgressChanged += OnMediaProgressChanged;

        BuildCategoryTree();
        RefreshChrome();
    }

    // ---- model plumbing ----------------------------------------------------

    private DownloadItemViewModel Track(DownloadRecord record)
    {
        if (_byId.TryGetValue(record.Id, out var existing)) return existing;
        var vm = new DownloadItemViewModel(record);
        _byId[record.Id] = vm;
        _items.Insert(0, vm);
        return vm;
    }

    private void OnDownloadChanged(object? sender, DownloadChangedEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            var vm = Track(e.Record);
            vm.RefreshAll();
            RefreshChrome();

            if (e.Record.Status == DownloadStatus.Complete && App.Config.ShowCompleteDialog)
            {
                var dialog = new DownloadCompleteWindow(e.Record) { Owner = this };
                dialog.Show();
            }
        });
    }

    private void OnProgressChanged(object? sender, DownloadProgressEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_byId.TryGetValue(e.Id, out var vm)) return;
            vm.BytesPerSecond = e.Progress.BytesPerSecond;
            vm.Eta = e.Progress.Eta;
            vm.Segments = e.Progress.Segments;
            vm.RefreshAll();
            RefreshChrome();
        });
    }

    private void OnMediaProgressChanged(object? sender, MediaProgressEventArgs e)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_byId.TryGetValue(e.Id, out var vm)) return;
            vm.BytesPerSecond = e.Progress.BytesPerSecond;
            vm.MediaStage = e.Progress.Stage;
            vm.MediaSegments = (e.Progress.Completed, e.Progress.Total);
            vm.RefreshAll();
            RefreshChrome();
        });
    }

    private void RefreshChrome()
    {
        var running = _items.Where(i => i.IsRunning).ToList();
        double total = running.Sum(i => i.BytesPerSecond);

        StatusText.Text = running.Count switch
        {
            0 when _items.Count == 0 => "Ready",
            0 => $"{_items.Count} in the list — none running",
            1 => "1 download running",
            _ => $"{running.Count} downloads running"
        };
        TotalSpeedText.Text = running.Count > 0 ? Humanise.Speed(total) : "";
        EmptyState.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var selected = Selected();
        ResumeButton.IsEnabled = selected is not null && selected.CanStart;
        PauseButton.IsEnabled = selected is not null && selected.CanPause;
        RemoveButton.IsEnabled = selected is not null;
        OpenFolderButton.IsEnabled = selected is not null;
    }

    private DownloadItemViewModel? Selected() =>
        DownloadList.SelectedItem as DownloadItemViewModel;

    private IReadOnlyList<DownloadItemViewModel> SelectedMany() =>
        DownloadList.SelectedItems.Cast<DownloadItemViewModel>().ToList();

    // ---- category tree -----------------------------------------------------

    private void BuildCategoryTree()
    {
        CategoryTree.Items.Clear();

        CategoryTree.Items.Add(new TreeViewItem { Header = "All downloads", Tag = "all" });
        CategoryTree.Items.Add(new TreeViewItem { Header = "Running", Tag = "state:running" });
        CategoryTree.Items.Add(new TreeViewItem { Header = "Finished", Tag = "state:complete" });

        var byType = new TreeViewItem { Header = "By type", Tag = "all", IsExpanded = true };
        foreach (var category in App.Manager.Categories())
        {
            byType.Items.Add(new TreeViewItem
            {
                Header = category.Name,
                Tag = "cat:" + category.Id
            });
        }
        CategoryTree.Items.Add(byType);

        if (CategoryTree.Items.Count > 0 && CategoryTree.Items[0] is TreeViewItem first)
            first.IsSelected = true;
    }

    private void OnCategorySelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is not TreeViewItem item) return;
        var tag = item.Tag as string ?? "all";

        _categoryFilter = null;
        _stateFilter = null;

        if (tag.StartsWith("cat:", StringComparison.Ordinal))
            _categoryFilter = tag[4..];
        else if (tag.StartsWith("state:", StringComparison.Ordinal))
            _stateFilter = tag[6..];

        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var view = CollectionViewSource.GetDefaultView(_items);
        if (view is null) return;

        view.Filter = _categoryFilter is null && _stateFilter is null
            ? null
            : o =>
            {
                if (o is not DownloadItemViewModel vm) return false;
                if (_categoryFilter is not null && vm.Record.CategoryId != _categoryFilter) return false;
                if (_stateFilter == "running" && !vm.IsRunning) return false;
                if (_stateFilter == "complete" && !vm.IsComplete) return false;
                return true;
            };
        view.Refresh();
    }

    // ---- commands ----------------------------------------------------------

    private void OnAddUrl(object sender, RoutedEventArgs e)
    {
        var dialog = new AddUrlWindow { Owner = this };
        dialog.ShowDialog();
    }

    private void OnResume(object sender, RoutedEventArgs e)
    {
        foreach (var vm in SelectedMany()) App.Manager.Start(vm.Id);
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        foreach (var vm in SelectedMany()) App.Manager.Pause(vm.Id);
    }

    private void OnPauseAll(object sender, RoutedEventArgs e) => App.Manager.PauseAll();

    private void OnRemove(object sender, RoutedEventArgs e) => RemoveSelected(deleteFile: false);

    private void OnRemoveWithFile(object sender, RoutedEventArgs e)
    {
        var selected = SelectedMany();
        if (selected.Count == 0) return;

        var answer = MessageBox.Show(
            selected.Count == 1
                ? $"Delete \"{selected[0].FileName}\" from disk as well?"
                : $"Delete {selected.Count} files from disk as well?",
            Branding.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer == MessageBoxResult.Yes) RemoveSelected(deleteFile: true);
    }

    private void RemoveSelected(bool deleteFile)
    {
        foreach (var vm in SelectedMany())
        {
            App.Manager.Remove(vm.Id, deleteFile);
            _byId.Remove(vm.Id);
            _items.Remove(vm);
        }
        RefreshChrome();
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        if (Selected() is { } vm) App.OpenFile(vm.FullPath);
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (Selected() is { } vm) App.OpenInExplorer(vm.FullPath);
    }

    private void OnCopyUrl(object sender, RoutedEventArgs e)
    {
        if (Selected() is { } vm)
        {
            try { Clipboard.SetText(vm.Url); } catch { /* clipboard can be locked */ }
        }
    }

    private void OnShowProgress(object sender, RoutedEventArgs e)
    {
        if (Selected() is { } vm)
            new ProgressWindow(vm) { Owner = this }.Show();
    }

    private void OnGrabber(object sender, RoutedEventArgs e)
    {
        new GrabberWindow { Owner = this }.Show();
    }

    private void OnScheduler(object sender, RoutedEventArgs e)
    {
        new SchedulerWindow { Owner = this }.ShowDialog();
    }

    private void OnOptions(object sender, RoutedEventArgs e)
    {
        new OptionsWindow { Owner = this }.ShowDialog();
    }

    private void OnToggleTheme(object sender, RoutedEventArgs e)
    {
        App.Config.Theme = App.Config.Theme == "dark" ? "light" : "dark";
        App.ApplyTheme(App.Config.Theme);
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshChrome();

    // ---- column sorting ----------------------------------------------------

    private string? _sortProperty;
    private ListSortDirection _sortDirection = ListSortDirection.Ascending;

    /// <summary>Header text -> the view-model property that column actually sorts on.</summary>
    private static readonly Dictionary<string, string> SortKeys = new()
    {
        ["Name"] = nameof(DownloadItemViewModel.FileName),
        ["Size"] = "Record.TotalBytes",
        ["Status"] = nameof(DownloadItemViewModel.ProgressPercent),
        ["Speed"] = nameof(DownloadItemViewModel.BytesPerSecond),
        ["Time left"] = nameof(DownloadItemViewModel.Eta),
        ["Connections"] = "Segments.Count",
        ["Resume"] = nameof(DownloadItemViewModel.ResumeText)
    };

    private void OnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader header) return;
        if (header.Role == GridViewColumnHeaderRole.Padding) return;
        if (header.Content is not string title) return;
        if (!SortKeys.TryGetValue(title, out var property)) return;

        _sortDirection = _sortProperty == property && _sortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending
            : ListSortDirection.Ascending;
        _sortProperty = property;

        var view = CollectionViewSource.GetDefaultView(_items);
        if (view is null) return;
        view.SortDescriptions.Clear();
        view.SortDescriptions.Add(new SortDescription(property, _sortDirection));
        view.Refresh();
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Selected() is not { } vm) return;
        if (vm.IsComplete) App.OpenFile(vm.FullPath);
        else new ProgressWindow(vm) { Owner = this }.Show();
    }

    // ---- drag and drop -----------------------------------------------------

    private void OnListDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.Text) || e.Data.GetDataPresent("UniformResourceLocator")
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnListDrop(object sender, DragEventArgs e)
    {
        string? text = e.Data.GetData(DataFormats.Text) as string;
        if (string.IsNullOrWhiteSpace(text)) return;

        foreach (var line in text.Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Uri.TryCreate(line.Trim(), UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                App.Manager.Add(uri.ToString());
            }
        }
    }

    // ---- window behaviour --------------------------------------------------

    public void FlashTaskbar()
    {
        if (!IsVisible) return;
        Activate();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && App.Config.MinimiseToTray) Hide();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing the window parks the app in the tray; quitting is an explicit choice from
        // the tray menu. A download manager that dies when you close its window is useless.
        if (App.Config.MinimiseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }
}
