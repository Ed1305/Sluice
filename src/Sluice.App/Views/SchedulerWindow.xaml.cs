using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Sluice.Store;

namespace Sluice.App.Views;

public partial class SchedulerWindow : Window
{
    private readonly List<CheckBox> _dayBoxes = new();
    private QueueRecord? _current;

    public SchedulerWindow()
    {
        InitializeComponent();

        foreach (var day in new[]
        {
            DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
            DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday
        })
        {
            var box = new CheckBox
            {
                Content = day.ToString()[..3],
                Tag = day,
                Margin = new Thickness(0, 0, 12, 0)
            };
            _dayBoxes.Add(box);
            DaysPanel.Children.Add(box);
        }

        ReloadQueues();
    }

    private void ReloadQueues()
    {
        var queues = App.Manager.Queues().ToList();
        QueueList.ItemsSource = queues;
        if (queues.Count > 0) QueueList.SelectedIndex = 0;
    }

    private void OnQueueSelected(object sender, SelectionChangedEventArgs e)
    {
        Save();                                   // keep edits when switching queues
        _current = QueueList.SelectedItem as QueueRecord;
        if (_current is null) return;

        var s = _current.Schedule;
        NameBox.Text = _current.Name;
        NameBox.IsEnabled = !_current.IsBuiltIn;
        KindBox.SelectedIndex = _current.Kind == QueueKind.Synchronisation ? 1 : 0;
        KindBox.IsEnabled = !_current.IsBuiltIn;

        StartEnabledBox.IsChecked = s.StartEnabled;
        StartTimeBox.Text = s.StartTime.ToString(@"hh\:mm");
        StopEnabledBox.IsChecked = s.StopEnabled;
        StopTimeBox.Text = s.StopTime.ToString(@"hh\:mm");
        PeriodBox.Text = s.PeriodMinutes.ToString();
        ConcurrentBox.Text = _current.MaxConcurrentFiles.ToString();
        CompletionBox.SelectedIndex = (int)s.OnComplete;
        CompletionPathBox.Text = s.OpenFilePath ?? "";

        foreach (var box in _dayBoxes)
            box.IsChecked = s.Days.Count == 0 || s.Days.Contains((DayOfWeek)box.Tag);

        PeriodPanel.Visibility = _current.Kind == QueueKind.Synchronisation
            ? Visibility.Visible : Visibility.Collapsed;

        ItemList.ItemsSource = _current.Items
            .Select(id => App.Manager.All().FirstOrDefault(d => d.Id == id))
            .Where(d => d is not null)
            .ToList();
    }

    private void Save()
    {
        if (_current is null) return;

        if (!_current.IsBuiltIn)
        {
            if (NameBox.Text.Trim() is { Length: > 0 } name) _current.Name = name;
            _current.Kind = KindBox.SelectedIndex == 1
                ? QueueKind.Synchronisation : QueueKind.Download;
        }

        var s = _current.Schedule;
        s.StartEnabled = StartEnabledBox.IsChecked == true;
        s.StopEnabled = StopEnabledBox.IsChecked == true;
        if (ParseTime(StartTimeBox.Text) is TimeSpan start) s.StartTime = start;
        if (ParseTime(StopTimeBox.Text) is TimeSpan stop) s.StopTime = stop;

        if (int.TryParse(PeriodBox.Text.Trim(), out int period))
            s.PeriodMinutes = Math.Max(5, period);
        if (int.TryParse(ConcurrentBox.Text.Trim(), out int concurrent))
            _current.MaxConcurrentFiles = Math.Clamp(concurrent, 1, 10);

        s.OnComplete = (CompletionAction)Math.Max(CompletionBox.SelectedIndex, 0);
        s.OpenFilePath = CompletionPathBox.Text.Trim() is { Length: > 0 } path ? path : null;

        var chosen = _dayBoxes.Where(b => b.IsChecked == true)
            .Select(b => (DayOfWeek)b.Tag).ToList();
        // All seven selected is the same as "every day": store it as the simpler empty list.
        s.Days = chosen.Count == 7 ? new List<DayOfWeek>() : chosen;

        App.Manager.UpsertQueue(_current);
    }

    private static TimeSpan? ParseTime(string text) =>
        TimeSpan.TryParseExact(text.Trim(), new[] { @"hh\:mm", @"h\:mm" },
            CultureInfo.InvariantCulture, out var value) ? value : null;

    // ---- commands ----------------------------------------------------------

    private void OnSave(object sender, RoutedEventArgs e)
    {
        Save();
        ReloadQueues();
    }

    private void OnClose(object sender, RoutedEventArgs e)
    {
        Save();
        Close();
    }

    private void OnNewQueue(object sender, RoutedEventArgs e)
    {
        Save();
        var queue = new QueueRecord { Name = "New queue" };
        App.Manager.UpsertQueue(queue);
        ReloadQueues();
        QueueList.SelectedItem = App.Manager.Queues().FirstOrDefault(q => q.Id == queue.Id);
    }

    private void OnDeleteQueue(object sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        if (_current.IsBuiltIn)
        {
            MessageBox.Show("The two built-in queues cannot be removed.",
                Branding.Name, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        App.Manager.RemoveQueue(_current.Id);
        _current = null;
        ReloadQueues();
    }

    private void OnStartNow(object sender, RoutedEventArgs e)
    {
        Save();
        if (_current is not null) App.Scheduler.StartQueue(_current);
    }

    private void OnMoveUp(object sender, RoutedEventArgs e) => Move(-1);
    private void OnMoveDown(object sender, RoutedEventArgs e) => Move(1);

    private void Move(int delta)
    {
        if (_current is null || ItemList.SelectedItem is not DownloadRecord record) return;
        int index = _current.Items.IndexOf(record.Id);
        int target = index + delta;
        if (index < 0 || target < 0 || target >= _current.Items.Count) return;

        (_current.Items[index], _current.Items[target]) = (_current.Items[target], _current.Items[index]);
        App.Manager.UpsertQueue(_current);
        OnQueueSelected(this, null!);
        ItemList.SelectedIndex = target;
    }

    private void OnRemoveItem(object sender, RoutedEventArgs e)
    {
        if (_current is null || ItemList.SelectedItem is not DownloadRecord record) return;
        _current.Items.Remove(record.Id);
        App.Manager.UpsertQueue(_current);
        OnQueueSelected(this, null!);
    }
}
