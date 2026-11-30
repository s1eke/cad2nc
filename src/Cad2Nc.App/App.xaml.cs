using System.Text;
using Microsoft.UI.Xaml;

namespace Cad2Nc.App;

public partial class App : Microsoft.UI.Xaml.Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
        UnhandledException += OnUnhandledException;
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        Program.AttachWindow(_window);
        _window.Activate();
    }

    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        TryWriteCrashLog(e.Exception, e.Message);
    }

    internal static void TryWriteCrashLog(Exception? exception, string? message)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData)) return;
            var dir = Path.Combine(localAppData, "CAD2NC");
            Directory.CreateDirectory(dir);
            var logPath = Path.Combine(dir, "crash.log");
            var entry = new StringBuilder()
                .AppendLine($"=== {DateTimeOffset.UtcNow:O} ===")
                .AppendLine(string.IsNullOrWhiteSpace(message) ? "(no message)" : message)
                .AppendLine(exception?.ToString() ?? "(no exception)")
                .AppendLine()
                .ToString();
            File.AppendAllText(logPath, entry, Encoding.UTF8);
        }
        catch
        {
            // Crash logging must never throw or mask the original failure.
        }
    }
}
