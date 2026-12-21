using System.IO;

namespace Sluice.App;

/// <summary>
/// The entry point, written by hand rather than generated.
///
/// WPF normally generates a static Main into App.g.cs from the ApplicationDefinition. That
/// generated entry point ends up in the compilation twice when the markup compiler runs its
/// two-pass build — the pass it uses whenever XAML references types declared in the same
/// assembly, which this app does for SegmentChart and the converters. The documented way out
/// is to make App.xaml a Page, which stops the generation, and own the entry point here.
///
/// It also gives us somewhere to put first-chance failure handling that runs before any
/// window exists.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            // Last resort: the dispatcher handler in App covers the UI thread, but a crash on
            // a worker thread would otherwise die silently with no explanation.
            try
            {
                var detail = (e.ExceptionObject as Exception)?.ToString() ?? "unknown error";
                var log = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Sluice", "crash.log");
                Directory.CreateDirectory(Path.GetDirectoryName(log)!);
                File.AppendAllText(log, $"{DateTimeOffset.Now:O}  {detail}{Environment.NewLine}");
            }
            catch { }
        };

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}
