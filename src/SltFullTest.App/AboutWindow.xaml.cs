using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using SltFullTest.Core;

namespace SltFullTest.App;

public partial class AboutWindow : Window
{
    private readonly PortalUpdateChecker _checker = new();
    private string? _updateUrl;

    public AboutWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Versão {PortalUpdateChecker.CurrentVersion} para Windows x64 · Licença MIT";
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        CheckUpdateBtn.IsEnabled = false;
        CheckUpdateBtn.Content = "Consultando portal…";
        UpdateBanner.Visibility = Visibility.Visible;
        UpdateStatusText.Text = "Consultando a versão mais recente no portal Smells Like Tech…";
        UpdateStatusText.Foreground = (Brush)FindResource("TextPrimary");
        UpdateMetaText.Text = PortalUpdateChecker.PortalReleaseApiUrl;
        DownloadUpdateBtn.Visibility = Visibility.Collapsed;

        try
        {
            var info = await _checker.CheckAsync();
            if (info.UpdateAvailable)
            {
                UpdateStatusText.Text = $"Nova versão {info.LatestVersion} disponível! (Instalada: {info.CurrentVersion})";
                UpdateStatusText.Foreground = (Brush)FindResource("OkGreen");
                UpdateMetaText.Text = string.IsNullOrWhiteSpace(info.Sha256)
                    ? $"Fonte: {info.SourceName}"
                    : $"Fonte: {info.SourceName} · SHA-256: {info.Sha256[..16]}…";
                _updateUrl = info.DownloadUrl;
                DownloadUpdateBtn.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateStatusText.Text = $"Seu SLT Full Test já está na versão mais recente ({info.CurrentVersion}).";
                UpdateStatusText.Foreground = (Brush)FindResource("InfoCyan");
                UpdateMetaText.Text = $"Fonte: {info.SourceName} · Publicada: {info.LatestVersion}";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = $"Não foi possível consultar atualizações agora: {ex.Message}";
            UpdateStatusText.Foreground = (Brush)FindResource("DangerRed");
            UpdateMetaText.Text = "Verifique sua conexão com a internet ou abra diretamente o portal.";
        }
        finally
        {
            CheckUpdateBtn.IsEnabled = true;
            CheckUpdateBtn.Content = "Verificar atualização no portal";
        }
    }

    private void DownloadUpdate_Click(object sender, RoutedEventArgs e) => OpenUrl(_updateUrl ?? PortalUpdateChecker.PortalAppUrl);
    private void Portal_Click(object sender, RoutedEventArgs e) => OpenUrl(PortalUpdateChecker.PortalAppUrl);
    private void GitHub_Click(object sender, RoutedEventArgs e) => OpenUrl(PortalUpdateChecker.GitHubRepoUrl);
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }
}
