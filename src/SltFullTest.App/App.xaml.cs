using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace SltFullTest.App;

public partial class App : Application
{
    private bool _silentPreview;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        base.OnStartup(e);

        bool postReboot = false;
        string? sessionId = null;
        string? previewShotPath = null;

        for (int i = 0; i < e.Args.Length; i++)
        {
            switch (e.Args[i].ToLowerInvariant())
            {
                case "--post-reboot":
                    postReboot = true;
                    break;
                case "--session" when i + 1 < e.Args.Length:
                    sessionId = e.Args[++i];
                    break;
                case "--preview-shot" when i + 1 < e.Args.Length:
                    previewShotPath = e.Args[++i];
                    _silentPreview = true;
                    break;
            }
        }

        var window = new MainWindow(postReboot, sessionId, previewShotPath);
        MainWindow = window;
        window.Show();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            var logFile = Path.Combine(Path.GetTempPath(), "slt-full-test-ui-error.log");
            File.AppendAllText(logFile, $"[{DateTimeOffset.Now:O}] {e.Exception}\n");
        }
        catch { }

        if (!_silentPreview)
        {
            MessageBox.Show($"Erro inesperado na interface:\n{e.Exception.Message}", "SLT Full Test", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        e.Handled = true;
        if (_silentPreview) Shutdown(1);
    }
}
