using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using SltFullTest.Core;

namespace SltFullTest.App;

public partial class MainWindow : Window
{
    private readonly AppPaths _paths = new();
    private readonly SessionJournal _journal;
    private readonly QuarantineManager _quarantine;
    private readonly EngineProvisioner _provisioner;
    private readonly ISystemCommandExecutor _executor = new WindowsSystemCommandExecutor();
    private readonly PreBootScheduler _scheduler;
    private readonly CrashPostMortemAnalyzer _crashAnalyzer = new();

    private readonly bool _postRebootLaunch;
    private readonly string? _initialSessionId;
    private readonly string? _previewShotPath;

    private SessionState? _currentSession;
    private CancellationTokenSource? _activeRunCts;
    private string _lastAvUpdateNote = "Não atualizado nesta abertura";

    public MainWindow(bool postReboot = false, string? sessionId = null, string? previewShotPath = null)
    {
        InitializeComponent();
        _postRebootLaunch = postReboot;
        _initialSessionId = sessionId;
        _previewShotPath = previewShotPath;

        _paths.EnsureDirectories();
        _journal = new SessionJournal(_paths);
        _quarantine = new QuarantineManager(_paths);
        _provisioner = new EngineProvisioner(_paths);
        _scheduler = new PreBootScheduler(_paths, _journal, _executor);

        VersionPillText.Text = $"v{PortalUpdateChecker.CurrentVersion}";
        UpdateAdminBadge();

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await Task.Run(() => HardwareProbe.CollectSummary()).ContinueWith(t =>
        {
            Dispatcher.Invoke(() => ApplyHardwareSummary(t.Result));
        });

        ReconcileAndRefreshSessions();
        RefreshQuarantineAndAllowlist();
        RefreshEnginesList();

        if (_postRebootLaunch || _currentSession?.Status == SessionStatus.InterruptedCrash)
        {
            MainTabs.SelectedIndex = 1; // Abre automaticamente nos Resultados / Diagnóstico pós-reinício!
        }

        if (!string.IsNullOrWhiteSpace(_previewShotPath))
        {
            await Task.Delay(600);
            SaveWindowScreenshot(_previewShotPath);
            Close();
        }
    }

    private void UpdateAdminBadge()
    {
        bool isAdmin = IsRunningAsAdministrator();
        AdminBadgeText.Text = isAdmin ? "Administrador" : "Usuário padrão (eleve p/ pré-boot)";
        AdminBadge.Background = isAdmin ? new SolidColorBrush(Color.FromRgb(0x16, 0x29, 0x20)) : new SolidColorBrush(Color.FromRgb(0x33, 0x24, 0x10));
        AdminBadge.BorderBrush = (Brush)FindResource(isAdmin ? "OkGreen" : "WarnYellow");
        AdminBadgeText.Foreground = (Brush)FindResource(isAdmin ? "OkGreen" : "WarnYellow");
    }

    private static bool IsRunningAsAdministrator()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private void ApplyHardwareSummary(HardwareSummary hw)
    {
        HwCpuText.Text = $"CPU: {hw.CpuName} ({hw.LogicalProcessors} threads)";
        var ramList = hw.RamModules.Count > 0 ? $" · {string.Join(" | ", hw.RamModules)}" : "";
        HwRamText.Text = $"RAM: {hw.TotalRamMb / 1024.0:F1} GB total ({hw.FreeRamMb / 1024.0:F1} GB livres){ramList}";
        HwBoardText.Text = $"Placa-mãe: {hw.Motherboard} · BIOS: {hw.BiosVersion}";
        HwGpuText.Text = hw.GpuNames.Count > 0 ? $"GPU: {string.Join(" | ", hw.GpuNames)}" : "GPU: não identificada via WMI";
        HwDisksText.Text = hw.Disks.Count > 0 ? $"Discos: {string.Join(" | ", hw.Disks)}" : "Discos: não identificados";
    }

    private void ReconcileAndRefreshSessions()
    {
        var sessions = _journal.ListSessions().ToList();

        // Verifica se a sessão mais recente (ou solicitada via --session) ficou interrompida por queda/BSOD
        var target = !string.IsNullOrWhiteSpace(_initialSessionId)
            ? sessions.FirstOrDefault(s => s.SessionId == _initialSessionId) ?? _journal.LoadState(_initialSessionId)
            : sessions.FirstOrDefault();

        if (target is not null && target.Status == SessionStatus.Running)
        {
            var entries = _journal.ReadJournal(target.SessionId);
            var reconciled = _crashAnalyzer.ReconcileAfterReboot(target, entries);
            if (reconciled.Status == SessionStatus.InterruptedCrash)
            {
                _journal.SaveStateAtomic(reconciled);
                _journal.AppendLog(reconciled.SessionId, "ERROR", "CRASH_DETECTED", reconciled.CrashDiagnosis?.ProbableCause ?? "Sessão interrompida.");
                sessions = _journal.ListSessions().ToList();
                target = reconciled;
            }
        }

        CmbSessions.ItemsSource = sessions.Select(s => $"{s.SessionId}  [{s.Status}]  ({s.CreatedAtUtc.ToLocalTime():dd/MM HH:mm})").ToList();
        CmbSessions.Tag = sessions;

        if (target is not null)
        {
            int idx = sessions.FindIndex(s => s.SessionId == target.SessionId);
            if (idx >= 0) CmbSessions.SelectedIndex = idx;
            DisplaySession(target);
        }
        else
        {
            DisplaySession(null);
        }
    }

    private void DisplaySession(SessionState? session)
    {
        _currentSession = session;
        if (session is null)
        {
            CrashAlertBanner.Visibility = Visibility.Collapsed;
            SessionSummaryHeader.Text = "Nenhuma sessão executada ainda.";
            SessionSummaryMeta.Text = "Escolha os testes desejados na aba 1 e agende o diagnóstico pré-boot ou execute agora.";
            ResultsList.ItemsSource = null;
            RefreshThreatsView(null);
            return;
        }

        SessionSummaryHeader.Text = $"Sessão {session.SessionId} — {FormatSessionStatus(session.Status)}";
        SessionSummaryMeta.Text = $"Máquina: {session.MachineName} · Modo: {session.Plan.Mode} · Criada: {session.CreatedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} · Antivírus: {session.AntivirusUpdateStatus}";

        if (session.CrashDiagnosis is { WasInterrupted: true } crash)
        {
            CrashAlertBanner.Visibility = Visibility.Visible;
            CrashTitleText.Text = crash.Title;
            CrashCauseText.Text = crash.ProbableCause;
            CrashStageText.Text = $"Último checkpoint gravado em disco antes da queda: {crash.LastKnownStage}" +
                (crash.LastHeartbeatUtc.HasValue ? $" ({crash.LastHeartbeatUtc.Value.ToLocalTime():dd/MM/yyyy HH:mm:ss})" : "");
            CrashStepsText.Text = string.Join(Environment.NewLine, crash.NextSteps.Select((s, i) => $"{i + 1}. {s}"));
            CrashEvidencesText.Text = crash.SystemEvidences.Count > 0
                ? "Evidências do Windows:\n" + string.Join(Environment.NewLine, crash.SystemEvidences.Take(6).Select(ev =>
                    $"• [{ev.TimestampUtc.ToLocalTime():dd/MM HH:mm:ss}] {ev.Source} (ID {ev.EventId}): {ev.Description}"))
                : "Nenhum evento adicional de BugCheck/Kernel-Power encontrado no log do sistema para esta janela.";
        }
        else
        {
            CrashAlertBanner.Visibility = Visibility.Collapsed;
        }

        ResultsList.ItemsSource = session.Results.Select(r => new ResultRowView(r, this)).ToList();
        RefreshThreatsView(session);
    }

    private void RefreshThreatsView(SessionState? session)
    {
        var threats = session?.Threats ?? new List<ThreatFinding>();
        NoThreatsText.Visibility = threats.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ThreatsList.ItemsSource = threats.Select(t => new ThreatRowView(t)).ToList();
    }

    private void RefreshQuarantineAndAllowlist()
    {
        var q = _quarantine.ListQuarantine().Where(x => x.IsActive).ToList();
        NoQuarantineText.Visibility = q.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        QuarantineList.ItemsSource = q;

        var allow = _quarantine.ListAllowlist().ToList();
        NoAllowlistText.Visibility = allow.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AllowlistView.ItemsSource = allow;
    }

    private void RefreshEnginesList()
    {
        var statuses = _provisioner.InspectAll();
        EnginesList.ItemsSource = statuses.Select(s => new EngineRowView(s, this)).ToList();
    }

    private DiagnosticPlan BuildPlanFromUi()
    {
        int.TryParse(TxtRamPasses.Text, out int ramPasses);
        int.TryParse(TxtRamMb.Text, out int ramMb);
        int.TryParse(TxtCpuSec.Text, out int cpuSec);
        int.TryParse(TxtGpuSec.Text, out int gpuSec);

        var mode = CmbPreBootMode.SelectedIndex switch
        {
            1 => PreBootMode.PreDesktopFullscreen,
            2 => PreBootMode.WindowsMemoryDiagnostic,
            3 => PreBootMode.WinReOffline,
            _ => PreBootMode.PreLogonSystem
        };

        return new DiagnosticPlan
        {
            Mode = mode,
            AutoRebootAfterPreBootTests = ChkAutoRebootAfter.IsChecked == true,
            RunRamTest = ChkRam.IsChecked == true,
            RamPasses = ramPasses <= 0 ? 3 : Math.Clamp(ramPasses, 1, 10),
            RamTargetMegabytes = Math.Max(0, ramMb),
            ScheduleWindowsMemDiag = ChkWinMemDiag.IsChecked == true,
            RunCpuTest = ChkCpu.IsChecked == true,
            CpuDurationSeconds = cpuSec <= 0 ? 60 : Math.Clamp(cpuSec, 5, 600),
            RunGpuTest = ChkGpu.IsChecked == true,
            GpuDurationSeconds = gpuSec <= 0 ? 45 : Math.Clamp(gpuSec, 10, 300),
            RunStorageTest = ChkStorage.IsChecked == true,
            ScheduleChkdskOnBoot = ChkBootChkdsk.IsChecked == true,
            RunSystemIntegrity = ChkSystem.IsChecked == true,
            RepairSystemErrors = ChkRepairSystem.IsChecked == true,
            RunAntivirus = ChkAntivirus.IsChecked == true,
            UpdateAntivirusBeforeReboot = ChkUpdateAvBeforeReboot.IsChecked == true,
            AutoQuarantineDetectedThreats = ChkAutoQuarantine.IsChecked == true
        };
    }

    private async Task EnsureAntivirusUpdatedIfRequestedAsync(DiagnosticPlan plan)
    {
        if (!plan.RunAntivirus || !plan.UpdateAntivirusBeforeReboot) return;
        await RunAntivirusUpdateInternalAsync();
    }

    private async Task RunAntivirusUpdateInternalAsync()
    {
        ShowLiveProgress("Atualizando definições do antivírus (ClamAV / Microsoft Defender)...", 25);
        try
        {
            var av = new AntivirusEngine(_paths, _provisioner, _quarantine, _executor);
            var prog = new Progress<string>(msg => Dispatcher.Invoke(() => LiveStatusText.Text = msg));
            var (_, summary) = await av.UpdateSignaturesBeforeRebootAsync(prog);
            _lastAvUpdateNote = summary;
            AvUpdateStatusSummary.Text = "Antivírus: " + summary;
            AvTabStatusText.Text = summary;
            FooterStatusText.Text = "Definições do antivírus verificadas/atualizadas.";
        }
        catch (Exception ex)
        {
            _lastAvUpdateNote = $"Erro ao atualizar antivírus: {ex.Message}";
            AvTabStatusText.Text = _lastAvUpdateNote;
        }
        finally
        {
            HideLiveProgress();
        }
    }

    private async void UpdateAntivirus_Click(object sender, RoutedEventArgs e)
    {
        await RunAntivirusUpdateInternalAsync();
    }

    private async void ScheduleOnly_Click(object sender, RoutedEventArgs e)
    {
        await ScheduleInternalAsync(rebootNow: false);
    }

    private async void ScheduleAndReboot_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show(
            "O SLT Full Test vai atualizar o antivírus (se marcado), agendar os testes selecionados para rodar antes da abertura do Windows e reiniciar este PC em 5 segundos.\n\nSalve qualquer trabalho aberto antes de continuar. Deseja reiniciar agora?",
            "Confirmar Reinício para Diagnóstico Pré-Boot",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        await ScheduleInternalAsync(rebootNow: true);
    }

    private async Task ScheduleInternalAsync(bool rebootNow)
    {
        var plan = BuildPlanFromUi();
        if (plan.EnabledTests().Count == 0)
        {
            MessageBox.Show("Selecione pelo menos um teste antes de agendar.", "SLT Full Test", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (!IsRunningAsAdministrator())
        {
            var elevate = MessageBox.Show(
                "O agendamento pré-boot exige privilégios de Administrador. Deseja reabrir o SLT Full Test como Administrador?",
                "Permissão de Administrador Necessária",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (elevate == MessageBoxResult.Yes) RestartElevated();
            return;
        }

        await EnsureAntivirusUpdatedIfRequestedAsync(plan);

        var appExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "SLT-Full-Test.exe");
        var runnerExe = Path.Combine(AppContext.BaseDirectory, "SltFullTest.Runner.exe");

        var outcome = await _scheduler.SchedulePreBootAsync(plan, appExe, runnerExe, _lastAvUpdateNote);
        ReconcileAndRefreshSessions();

        if (!outcome.Success)
        {
            MessageBox.Show(outcome.Summary, "Falha ao Agendar Pré-Boot", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        FooterStatusText.Text = $"Sessão {plan.SessionId} agendada para o próximo reinício.";
        if (rebootNow)
        {
            await _scheduler.TriggerRebootAsync(delaySeconds: 5);
        }
        else
        {
            MessageBox.Show(
                $"Diagnóstico pré-boot agendado com sucesso!\n\nSessão: {plan.SessionId}\nAções:\n• " + string.Join("\n• ", outcome.ActionsApplied) +
                "\n\nQuando você reiniciar o computador, os testes serão executados e o SLT Full Test abrirá automaticamente com o relatório.",
                "Pré-Boot Agendado",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private async void RunOnlineNow_Click(object sender, RoutedEventArgs e)
    {
        var plan = BuildPlanFromUi();
        if (plan.EnabledTests().Count == 0)
        {
            MessageBox.Show("Selecione pelo menos um teste para executar.", "SLT Full Test", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await EnsureAntivirusUpdatedIfRequestedAsync(plan);

        _activeRunCts?.Dispose();
        _activeRunCts = new CancellationTokenSource();
        SetExecutionButtonsEnabled(false);
        ShowLiveProgress("Iniciando bateria de testes em modo online...", 2);

        try
        {
            var initial = new SessionState
            {
                SessionId = plan.SessionId,
                Plan = plan,
                Status = SessionStatus.Planned,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                AntivirusUpdateStatus = _lastAvUpdateNote,
                Results = plan.EnabledTests().Select(k => new TestResultRecord
                {
                    Kind = k,
                    DisplayName = CrashPostMortemAnalyzer.FormatTestName(k),
                    Outcome = TestOutcome.Pending,
                    Summary = "Aguardando..."
                }).ToList()
            };

            var orchestrator = new DiagnosticSessionOrchestrator(_paths, _journal, _scheduler, _provisioner, _quarantine, _executor);
            var finalState = await Task.Run(() => orchestrator.ExecuteSessionAsync(
                initial,
                isPreBootExecution: false,
                onStateUpdated: (st, msg) => Dispatcher.Invoke(() =>
                {
                    LiveStatusText.Text = msg;
                    LiveProgressBar.Value = st.LastCheckpoint?.ProgressPercent ?? 0;
                    DisplaySession(st);
                }),
                cancellationToken: _activeRunCts.Token));

            ReconcileAndRefreshSessions();
            DisplaySession(finalState);
            RefreshQuarantineAndAllowlist();
            MainTabs.SelectedIndex = 1;
            FooterStatusText.Text = $"Sessão {finalState.SessionId} concluída ({finalState.Status}).";
        }
        finally
        {
            HideLiveProgress();
            SetExecutionButtonsEnabled(true);
        }
    }

    private void CancelRun_Click(object sender, RoutedEventArgs e)
    {
        _activeRunCts?.Cancel();
        LiveStatusText.Text = "Interrompendo execução...";
    }

    private async void CancelSchedule_Click(object sender, RoutedEventArgs e)
    {
        var armed = _journal.ListSessions().FirstOrDefault(s => s.Status == SessionStatus.Armed);
        if (armed is null)
        {
            await _scheduler.DisarmPreBootTriggersAsync();
            MessageBox.Show("Nenhum agendamento pendente encontrado (gatilhos preventivamente limpos).", "SLT Full Test", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        await _scheduler.CancelScheduledSessionAsync(armed.SessionId);
        ReconcileAndRefreshSessions();
        FooterStatusText.Text = $"Agendamento da sessão {armed.SessionId} cancelado.";
    }

    private void PresetFull_Click(object sender, RoutedEventArgs e)
    {
        ChkRam.IsChecked = true; ChkCpu.IsChecked = true; ChkGpu.IsChecked = true;
        ChkStorage.IsChecked = true; ChkSystem.IsChecked = true; ChkAntivirus.IsChecked = true;
        ChkUpdateAvBeforeReboot.IsChecked = true; ChkRepairSystem.IsChecked = true;
        TxtRamPasses.Text = "3"; TxtCpuSec.Text = "60"; TxtGpuSec.Text = "45";
    }

    private void PresetRamStability_Click(object sender, RoutedEventArgs e)
    {
        ChkRam.IsChecked = true; ChkWinMemDiag.IsChecked = true; ChkCpu.IsChecked = true;
        ChkGpu.IsChecked = false; ChkStorage.IsChecked = true; ChkSystem.IsChecked = true; ChkAntivirus.IsChecked = false;
        TxtRamPasses.Text = "5"; TxtCpuSec.Text = "90";
    }

    private void PresetSecurity_Click(object sender, RoutedEventArgs e)
    {
        ChkRam.IsChecked = false; ChkCpu.IsChecked = false; ChkGpu.IsChecked = false;
        ChkStorage.IsChecked = true; ChkSystem.IsChecked = true; ChkRepairSystem.IsChecked = true;
        ChkAntivirus.IsChecked = true; ChkUpdateAvBeforeReboot.IsChecked = true;
    }

    private void CmbSessions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbSessions.Tag is List<SessionState> list && CmbSessions.SelectedIndex >= 0 && CmbSessions.SelectedIndex < list.Count)
            DisplaySession(list[CmbSessions.SelectedIndex]);
    }

    private void RefreshResults_Click(object sender, RoutedEventArgs e) => ReconcileAndRefreshSessions();

    private void ExportReport_Click(object sender, RoutedEventArgs e)
    {
        if (_currentSession is null)
        {
            MessageBox.Show("Nenhuma sessão selecionada para exportar.", "Exportar Relatório", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = "Relatório Markdown (*.md)|*.md|Texto (*.txt)|*.txt",
            FileName = $"SLT-Full-Test-{_currentSession.SessionId}.md"
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, DiagnosticSessionOrchestrator.BuildMarkdownReport(_currentSession));
            FooterStatusText.Text = $"Relatório salvo em {dlg.FileName}";
        }
    }

    private void OpenLogsFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = _currentSession is not null ? _paths.GetSessionDirectory(_currentSession.SessionId) : _paths.SessionsDirectory;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private async void ScanCustomFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Escolha uma pasta para varredura antivírus" };
        if (dlg.ShowDialog() != true) return;

        var plan = new DiagnosticPlan
        {
            RunRamTest = false, RunCpuTest = false, RunGpuTest = false,
            RunStorageTest = false, RunSystemIntegrity = false, RunAntivirus = true,
            UpdateAntivirusBeforeReboot = false,
            AntivirusScanPaths = [dlg.FolderName]
        };

        ShowLiveProgress($"Verificando pasta {dlg.FolderName}...", 30);
        try
        {
            var av = new AntivirusEngine(_paths, _provisioner, _quarantine, _executor);
            var (res, found) = await Task.Run(() => av.RunScanAsync(plan, u => Dispatcher.Invoke(() =>
            {
                LiveStatusText.Text = $"{u.Stage}: {u.Detail}";
                LiveProgressBar.Value = u.Percent;
            }), CancellationToken.None));

            var state = new SessionState
            {
                SessionId = plan.SessionId,
                Plan = plan,
                Status = SessionStatus.Completed,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                StartedAtUtc = res.StartedAtUtc,
                FinishedAtUtc = res.FinishedAtUtc,
                AntivirusUpdateStatus = _lastAvUpdateNote,
                Results = [res],
                Threats = found
            };
            _journal.SaveStateAtomic(state);
            ReconcileAndRefreshSessions();
            DisplaySession(state);
            RefreshQuarantineAndAllowlist();
            FooterStatusText.Text = res.Summary;
        }
        finally
        {
            HideLiveProgress();
        }
    }

    private void ThreatQuarantine_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _currentSession is null) return;
        var threat = _currentSession.Threats.FirstOrDefault(t => t.Id == id);
        if (threat is null) return;
        try
        {
            var q = _quarantine.QuarantineFile(threat.FilePath, threat.ThreatName, threat.Engine);
            UpdateThreatAction(id, ThreatAction.Quarantined, q.QuarantineId, "Isolado em quarentena (.sltq)");
            RefreshQuarantineAndAllowlist();
            FooterStatusText.Text = $"Arquivo colocado em quarentena: {threat.FilePath}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Erro ao colocar em quarentena", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void ThreatDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _currentSession is null) return;
        var threat = _currentSession.Threats.FirstOrDefault(t => t.Id == id);
        if (threat is null) return;
        if (MessageBox.Show($"Excluir permanentemente:\n{threat.FilePath}?", "Confirmar Exclusão Permanente", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        try
        {
            _quarantine.DeletePermanently(threat.FilePath, threat.QuarantineId);
            UpdateThreatAction(id, ThreatAction.Deleted, threat.QuarantineId, "Excluído permanentemente");
            RefreshQuarantineAndAllowlist();
            FooterStatusText.Text = $"Ameaça excluída permanentemente: {threat.FilePath}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Erro ao excluir", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void ThreatAllow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _currentSession is null) return;
        var threat = _currentSession.Threats.FirstOrDefault(t => t.Id == id);
        if (threat is null) return;
        try
        {
            _quarantine.AllowIndefinitely(threat.FilePath, threat.Sha256, "Permitido indefinidamente pelo usuário", threat.QuarantineId);
            UpdateThreatAction(id, ThreatAction.AllowedIndefinitely, threat.QuarantineId, "Permitido indefinidamente neste dispositivo");
            RefreshQuarantineAndAllowlist();
            FooterStatusText.Text = $"Arquivo permitido indefinidamente: {threat.FilePath}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Erro ao permitir", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void QuarantineRestore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string qid }) return;
        try
        {
            var dest = _quarantine.RestoreFromQuarantine(qid);
            RefreshQuarantineAndAllowlist();
            FooterStatusText.Text = $"Restaurado com integridade SHA-256 confirmada para: {dest}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Erro ao restaurar", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void QuarantineAllow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string qid }) return;
        var rec = _quarantine.ListQuarantine().FirstOrDefault(r => r.QuarantineId == qid);
        if (rec is null) return;
        try
        {
            _quarantine.AllowIndefinitely(rec.OriginalPath, rec.Sha256, "Restaurado e permitido indefinidamente", qid);
            RefreshQuarantineAndAllowlist();
            FooterStatusText.Text = $"Restaurado e permitido indefinidamente: {rec.OriginalPath}";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Erro", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void QuarantineDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string qid }) return;
        if (MessageBox.Show("Excluir este item da quarentena permanentemente?", "Confirmar Exclusão", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        try
        {
            _quarantine.DeletePermanently(null, qid);
            RefreshQuarantineAndAllowlist();
            FooterStatusText.Text = "Item removido permanentemente da quarentena.";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Erro", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void RevokeAllow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id }) return;
        _quarantine.RevokeAllowlist(id);
        RefreshQuarantineAndAllowlist();
        FooterStatusText.Text = "Permissão indefinida revogada.";
    }

    private void UpdateThreatAction(string threatId, ThreatAction action, string? qid, string note)
    {
        if (_currentSession is null) return;
        var updated = _currentSession.Threats.Select(t => t.Id == threatId
            ? t with { Action = action, QuarantineId = qid, Notes = note }
            : t).ToList();
        _currentSession = _currentSession with { Threats = updated };
        _journal.SaveStateAtomic(_currentSession);
        RefreshThreatsView(_currentSession);
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string url } && !string.IsNullOrWhiteSpace(url))
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private async void DownloadEngine_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string engineId } btn) return;
        btn.IsEnabled = false;
        ShowLiveProgress($"Baixando motor oficial '{engineId}' do GitHub...", 35);
        try
        {
            var prog = new Progress<string>(msg => Dispatcher.Invoke(() => LiveStatusText.Text = msg));
            var path = await _provisioner.ProvisionFromGitHubAsync(engineId, prog);
            RefreshEnginesList();
            FooterStatusText.Text = $"Motor '{engineId}' instalado em {path}";
            MessageBox.Show($"Motor instalado com sucesso!\n\nLocal: {path}", "Motor Open-Source Instalado", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Falha ao baixar motor '{engineId}': {ex.Message}", "Erro no Download", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            HideLiveProgress();
            btn.IsEnabled = true;
        }
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var about = new AboutWindow { Owner = this };
        about.ShowDialog();
    }

    private void ShowLiveProgress(string message, double percent)
    {
        LiveStatusBar.Visibility = Visibility.Visible;
        LiveStatusText.Text = message;
        LiveProgressBar.Value = percent;
    }

    private void HideLiveProgress() => LiveStatusBar.Visibility = Visibility.Collapsed;

    private void SetExecutionButtonsEnabled(bool enabled)
    {
        BtnScheduleAndReboot.IsEnabled = enabled;
        BtnScheduleOnly.IsEnabled = enabled;
        BtnRunOnlineNow.IsEnabled = enabled;
    }

    private static void RestartElevated()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch { }
    }

    private void SaveWindowScreenshot(string outputPath)
    {
        UpdateLayout();
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var width = Math.Max(1, (int)Math.Ceiling(RootCanvas.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(RootCanvas.ActualHeight));
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(RootCanvas);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outputPath);
        encoder.Save(fs);
    }

    private static string FormatSessionStatus(SessionStatus status) => status switch
    {
        SessionStatus.Armed => "Agendada para o próximo reinício",
        SessionStatus.Running => "Em execução",
        SessionStatus.Completed => "Concluída",
        SessionStatus.InterruptedCrash => "INTERROMPIDA POR QUEDA / TELA AZUL",
        SessionStatus.Cancelled => "Cancelada",
        SessionStatus.Failed => "Falhou",
        _ => "Planejada"
    };

    private sealed class ResultRowView
    {
        public string DisplayName { get; }
        public string EngineUsed { get; }
        public string Summary { get; }
        public string Details { get; }
        public string RecommendationsText { get; }
        public string OutcomeLabel { get; }
        public Brush BadgeBackground { get; }

        public ResultRowView(TestResultRecord r, FrameworkElement res)
        {
            DisplayName = r.DisplayName;
            EngineUsed = string.IsNullOrWhiteSpace(r.EngineUsed) ? "Motor agendado" : $"Motor: {r.EngineUsed}";
            Summary = r.Summary;
            Details = r.Details;
            RecommendationsText = r.Recommendations.Count > 0 ? "Recomendações: " + string.Join(" | ", r.Recommendations) : "";
            (OutcomeLabel, BadgeBackground) = r.Outcome switch
            {
                TestOutcome.Passed => ("APROVADO", (Brush)res.FindResource("OkGreen")),
                TestOutcome.Warning => ("ATENÇÃO", (Brush)res.FindResource("WarnYellow")),
                TestOutcome.Failed => ("FALHA", (Brush)res.FindResource("DangerRed")),
                TestOutcome.Interrupted => ("INTERROMPIDO / QUEDA", (Brush)res.FindResource("DangerRed")),
                TestOutcome.Running => ("EM EXECUÇÃO", (Brush)res.FindResource("AccentOrange")),
                _ => ("PENDENTE", (Brush)res.FindResource("BgSurface"))
            };
        }
    }

    private sealed class ThreatRowView
    {
        public string Id { get; }
        public string ThreatName { get; }
        public string FilePath { get; }
        public string MetaLine { get; }

        public ThreatRowView(ThreatFinding f)
        {
            Id = f.Id;
            ThreatName = f.ThreatName;
            FilePath = f.FilePath;
            var shaShort = f.Sha256.Length > 16 ? f.Sha256[..16] + "…" : f.Sha256;
            MetaLine = $"Motor: {f.Engine} · Ação: {f.Action} · SHA-256: {shaShort}" + (string.IsNullOrWhiteSpace(f.Notes) ? "" : $" · {f.Notes}");
        }
    }

    private sealed class EngineRowView
    {
        public string Id { get; }
        public string Name { get; }
        public string Category { get; }
        public string License { get; }
        public string Description { get; }
        public string RepositoryUrl { get; }
        public string StatusText { get; }
        public Brush StatusBrush { get; }
        public Visibility DownloadButtonVisibility { get; }

        public EngineRowView(EngineInstallStatus st, FrameworkElement res)
        {
            Id = st.Info.Id;
            Name = st.Info.Name;
            Category = st.Info.Category;
            License = st.Info.License;
            Description = st.Info.Description;
            RepositoryUrl = st.Info.RepositoryUrl;
            StatusText = st.StatusText;
            StatusBrush = (Brush)res.FindResource(st.IsInstalled ? "OkGreen" : "TextSecondary");
            DownloadButtonVisibility = string.IsNullOrWhiteSpace(st.Info.AssetPattern) ? Visibility.Collapsed : Visibility.Visible;
        }
    }
}
