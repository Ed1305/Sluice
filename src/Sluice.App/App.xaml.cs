using System.Diagnostics;
using System.Windows;
using Sluice.App.Services;
using Sluice.App.Views;
using Sluice.Ipc;
using Sluice.Store;
using System.IO;

namespace Sluice.App;

public partial class App : System.Windows.Application
{
    private Mutex? _instanceLock;
    private JsonDownloadStore? _store;
    private CancellationTokenSource? _pipeCts;
    private TrayIcon? _tray;

    public static DownloadManager Manager { get; private set; } = null!;
    public static MediaCoordinator Media { get; private set; } = null!;
    public static QueueScheduler Scheduler { get; private set; } = null!;
    public static Settings Config { get; private set; } = null!;
    public static MainWindow? Main { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Single instance: a second launch (from the bridge, or a shortcut) should surface
        // the window that is already there, not start a competing copy with its own catalog.
        _instanceLock = new Mutex(true, IpcNames.InstanceMutex, out bool isFirst);
        if (!isFirst)
        {
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"{Branding.Name} hit an unexpected error:\n\n{args.Exception.Message}",
                Branding.Name, MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        _store = new JsonDownloadStore();
        Config = new Settings(_store);
        Media = new MediaCoordinator(_store, Config);
        Manager = new DownloadManager(_store, Config, Media);
        Scheduler = new QueueScheduler(_store, Manager);
        Scheduler.CompletionActionPending += OnCompletionActionPending;

        ApplyTheme(Config.Theme);
        Directory.CreateDirectory(Config.DefaultSaveFolder);

        Main = new MainWindow();
        _tray = new TrayIcon(Main);

        bool startHidden = e.Args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));
        if (!startHidden) Main.Show();

        // Listen for the browser extension's handoff, relayed by Sluice.Bridge.
        _pipeCts = new CancellationTokenSource();
        _ = PipeTransport.ListenAsync(OnBrowserMessageAsync, _pipeCts.Token);

        // A rebuild or a moved folder can leave the browser pointing at a host manifest that
        // is gone. Put it right quietly, for browsers the user already connected.
        _ = Task.Run(() =>
        {
            try { Services.BrowserSetup.RepairConnections(); } catch { }
        });

        OfferBrowserSetupOnce(startHidden);
    }

    private Task OnBrowserMessageAsync(AddDownloadMessage message)
    {
        // Comes off a pipe thread; every UI touch has to hop to the dispatcher.
        Dispatcher.Invoke(() =>
        {
            // A detected stream needs its manifest read before anything can be offered, so
            // it always goes through the quality picker rather than straight to the list.
            if (message.IsMedia)
            {
                var picker = new MediaDownloadWindow(message);
                picker.Show();
                picker.Activate();
                Main?.FlashTaskbar();
                return;
            }

            if (Config.ShowFileInfoDialog)
            {
                var dialog = new DownloadFileInfoWindow(message);
                if (Main?.IsVisible == true) dialog.Owner = Main;
                dialog.Show();
                dialog.Activate();
            }
            else
            {
                Manager.Add(
                    message.Url, message.FileName, message.Referrer,
                    message.UserAgent, message.Cookies, headers: message.Headers);
            }

            Main?.FlashTaskbar();
        });
        return Task.CompletedTask;
    }

    /// <summary>
    /// On the very first run, offer to wire the browsers up. Asked once and then never
    /// again, whatever the answer: a prompt that returns every launch is an annoyance.
    /// </summary>
    private void OfferBrowserSetupOnce(bool startedHidden)
    {
        if (startedHidden) return;
        if (Config.BrowserSetupOffered) return;
        Config.BrowserSetupOffered = true;

        Dispatcher.BeginInvoke(() =>
        {
            var answer = MessageBox.Show(
                $"Connect {Branding.Name} to your browsers now?\n\n" +
                "It registers itself with every browser it finds, then shows you how to load " +
                "the extension. Downloads and videos then come straight here.",
                Branding.Name, MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (answer == MessageBoxResult.Yes)
                new Views.ConnectBrowsersWindow { Owner = Main }.ShowDialog();
        });
    }

    /// <summary>
    /// Last chance to stop an automatic shutdown or sleep. A download manager that puts a
    /// machine to sleep with no warning is a bug report waiting to happen.
    /// </summary>
    private void OnCompletionActionPending(object? sender, CompletionActionEventArgs e)
    {
        if (e.Action is not (Store.CompletionAction.Shutdown or Store.CompletionAction.Sleep))
            return;

        var verb = e.Action == Store.CompletionAction.Shutdown ? "shut down" : "sleep";
        var answer = Dispatcher.Invoke(() => MessageBox.Show(
            $"\"{e.Queue.Name}\" has finished, and is set to {verb} this computer.\n\n" +
            $"Go ahead? Choosing No leaves the computer on.",
            Branding.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning));

        e.Cancel = answer != MessageBoxResult.Yes;
    }

    public static void ApplyTheme(string theme)
    {
        var dictionaries = Current.Resources.MergedDictionaries;
        var wanted = new Uri(
            theme == "light" ? "Themes/Light.xaml" : "Themes/Dark.xaml", UriKind.Relative);

        for (int i = 0; i < dictionaries.Count; i++)
        {
            var src = dictionaries[i].Source?.OriginalString ?? "";
            if (src.EndsWith("Dark.xaml", StringComparison.OrdinalIgnoreCase) ||
                src.EndsWith("Light.xaml", StringComparison.OrdinalIgnoreCase))
            {
                dictionaries[i] = new ResourceDictionary { Source = wanted };
                return;
            }
        }
        dictionaries.Add(new ResourceDictionary { Source = wanted });
    }

    public static void OpenInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
            else if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\""));
        }
        catch { /* nothing useful to tell the user here */ }
    }

    public static void OpenFile(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _pipeCts?.Cancel(); } catch { }
        Scheduler?.Dispose();
        _tray?.Dispose();
        Manager?.Dispose();
        _store?.Dispose();
        _instanceLock?.Dispose();
        base.OnExit(e);
    }
}
