using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace SltFullTest.Core;

public sealed record CommandResult(int ExitCode, string StdOut, string StdErr);

public interface ISystemCommandExecutor
{
    Task<CommandResult> RunAsync(string fileName, string arguments, CancellationToken cancellationToken = default, int timeoutSeconds = 60);
    void SetRunOnceValue(string name, string command);
    void DeleteRunOnceValue(string name);
}

public sealed class WindowsSystemCommandExecutor : ISystemCommandExecutor
{
    private const string RunOnceKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce";

    public async Task<CommandResult> RunAsync(string fileName, string arguments, CancellationToken cancellationToken = default, int timeoutSeconds = 60)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Falha ao iniciar {fileName}");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        return new CommandResult(proc.ExitCode, await stdoutTask, await stderrTask);
    }

    public void SetRunOnceValue(string name, string command)
    {
        using var key = Registry.LocalMachine.OpenSubKey(RunOnceKey, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunOnceKey, writable: true);
        key.SetValue(name, command, RegistryValueKind.String);
    }

    public void DeleteRunOnceValue(string name)
    {
        try
        {
            using var hklm = Registry.LocalMachine.OpenSubKey(RunOnceKey, writable: true);
            hklm?.DeleteValue(name, throwOnMissingValue: false);
        }
        catch { }

        try
        {
            using var hkcu = Registry.CurrentUser.OpenSubKey(RunOnceKey, writable: true);
            hkcu?.DeleteValue(name, throwOnMissingValue: false);
        }
        catch { }
    }
}

public sealed record ScheduleOutcome(bool Success, string Summary, List<string> ActionsApplied);

/// <summary>
/// Orquestra o agendamento pré-boot com garantia anti boot-loop:
/// - Sempre registra RunOnce pós-reinício para abrir o resumo/diagnóstico automaticamente;
/// - Desarma a tarefa pré-boot imediatamente ao entrar no Runner (antes de qualquer estresse).
/// </summary>
public sealed class PreBootScheduler
{
    public const string PreBootTaskName = "SLTFullTest-PreBootRunner";
    public const string PostRebootRunOnceName = "SLTFullTestPostReboot";
    public const string PreDesktopRunOnceName = "SLTFullTestPreDesktop";

    private readonly AppPaths _paths;
    private readonly SessionJournal _journal;
    private readonly ISystemCommandExecutor _executor;

    public PreBootScheduler(AppPaths paths, SessionJournal journal, ISystemCommandExecutor? executor = null)
    {
        _paths = paths;
        _journal = journal;
        _executor = executor ?? new WindowsSystemCommandExecutor();
    }

    public async Task<ScheduleOutcome> SchedulePreBootAsync(
        DiagnosticPlan plan,
        string appExecutablePath,
        string runnerExecutablePath,
        string antivirusUpdateNote,
        CancellationToken cancellationToken = default)
    {
        var actions = new List<string>();
        var results = plan.EnabledTests().Select(k => new TestResultRecord
        {
            Kind = k,
            DisplayName = CrashPostMortemAnalyzer.FormatTestName(k),
            Outcome = TestOutcome.Pending,
            Summary = "Agendado para execução no reinício."
        }).ToList();

        var state = new SessionState
        {
            SessionId = plan.SessionId,
            Plan = plan,
            Status = SessionStatus.Armed,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            TriggerDisarmed = false,
            AntivirusUpdateStatus = antivirusUpdateNote,
            Results = results
        };

        _journal.SaveStateAtomic(state);
        _journal.AppendLog(plan.SessionId, "INFO", "SCHEDULE", $"Sessão {plan.SessionId} armada em modo {plan.Mode}.");

        // 1) Garante abertura automática do app após o reinício (sucesso OU queda/BSOD)
        var postRebootCmd = $"\"{appExecutablePath}\" --post-reboot --session {plan.SessionId}";
        _executor.SetRunOnceValue(PostRebootRunOnceName, postRebootCmd);
        actions.Add($"RunOnce pós-reinício configurado ({PostRebootRunOnceName})");

        // 2) Modo pré-boot escolhido
        switch (plan.Mode)
        {
            case PreBootMode.PreLogonSystem:
            {
                var taskCmd = $"\\\"{runnerExecutablePath}\\\" --session {plan.SessionId} --root \\\"{_paths.RootDirectory}\\\"";
                var res = await _executor.RunAsync(
                    "schtasks.exe",
                    $"/Create /TN \"{PreBootTaskName}\" /TR \"{taskCmd}\" /SC ONSTART /RU SYSTEM /RL HIGHEST /F",
                    cancellationToken);
                if (res.ExitCode != 0)
                    return new ScheduleOutcome(false, $"Falha ao agendar tarefa pré-logon SYSTEM (requer Administrador): {res.StdErr} {res.StdOut}".Trim(), actions);
                actions.Add($"Tarefa ONSTART SYSTEM '{PreBootTaskName}' criada (auto-desarme imediato na entrada)");
                break;
            }
            case PreBootMode.PreDesktopFullscreen:
            {
                var cmd = $"\"{runnerExecutablePath}\" --session {plan.SessionId} --root \"{_paths.RootDirectory}\" --interactive";
                _executor.SetRunOnceValue(PreDesktopRunOnceName, cmd);
                actions.Add($"Runner interativo pré-desktop configurado via RunOnce one-shot ({PreDesktopRunOnceName})");
                break;
            }
            case PreBootMode.WindowsMemoryDiagnostic:
            {
                var bcd = await _executor.RunAsync("bcdedit.exe", "/bootsequence {memdiag}", cancellationToken);
                if (bcd.ExitCode != 0)
                    return new ScheduleOutcome(false, $"Falha ao agendar Diagnóstico de Memória do Windows via bcdedit: {bcd.StdErr} {bcd.StdOut}".Trim(), actions);
                actions.Add("Diagnóstico de Memória do Windows ({memdiag}) agendado em modo one-shot");
                break;
            }
            case PreBootMode.WinReOffline:
            {
                var scriptPath = WriteWinReOfflineScript(plan);
                var re = await _executor.RunAsync("reagentc.exe", "/boottore", cancellationToken);
                if (re.ExitCode != 0)
                    return new ScheduleOutcome(false, $"Falha ao armar WinRE one-shot (reagentc /boottore): {re.StdErr} {re.StdOut}".Trim(), actions);
                actions.Add($"Script offline WinRE gravado em {scriptPath} e WinRE one-shot armado");
                break;
            }
        }

        // 3) Agendamentos nativos complementares (opcionais)
        if (plan.ScheduleWindowsMemDiag && plan.Mode != PreBootMode.WindowsMemoryDiagnostic)
        {
            var bcd = await _executor.RunAsync("bcdedit.exe", "/bootsequence {memdiag}", cancellationToken);
            if (bcd.ExitCode == 0)
                actions.Add("Diagnóstico de Memória nativo do Windows ({memdiag}) enfileirado antes da inicialização");
        }

        if (plan.ScheduleChkdskOnBoot)
        {
            var sysDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:";
            var chk = await _executor.RunAsync("cmd.exe", $"/c echo S | chkdsk {sysDrive} /f", cancellationToken);
            if (chk.ExitCode == 0)
                actions.Add($"CHKDSK /f no boot nativo (BootExecute) agendado para {sysDrive}");
        }

        _journal.AppendLog(plan.SessionId, "INFO", "SCHEDULE", "Agendamento concluído: " + string.Join(" | ", actions));
        return new ScheduleOutcome(true, "Diagnóstico pré-boot agendado com sucesso.", actions);
    }

    public async Task DisarmPreBootTriggersAsync(string? sessionId = null, CancellationToken cancellationToken = default)
    {
        try { await _executor.RunAsync("schtasks.exe", $"/Delete /TN \"{PreBootTaskName}\" /F", cancellationToken, timeoutSeconds: 15); } catch { }
        try { _executor.DeleteRunOnceValue(PreDesktopRunOnceName); } catch { }
        if (!string.IsNullOrWhiteSpace(sessionId))
            _journal.AppendLog(sessionId, "INFO", "SAFETY", "Gatilhos pré-boot desarmados imediatamente (proteção anti boot-loop).");
    }

    public async Task CancelScheduledSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        await DisarmPreBootTriggersAsync(sessionId, cancellationToken);
        try { _executor.DeleteRunOnceValue(PostRebootRunOnceName); } catch { }

        var state = _journal.LoadState(sessionId);
        if (state is not null && state.Status == SessionStatus.Armed)
        {
            _journal.SaveStateAtomic(state with
            {
                Status = SessionStatus.Cancelled,
                TriggerDisarmed = true,
                FinishedAtUtc = DateTimeOffset.UtcNow
            });
            _journal.AppendLog(sessionId, "INFO", "SCHEDULE", "Agendamento cancelado pelo usuário.");
        }
    }

    public Task<CommandResult> TriggerRebootAsync(int delaySeconds = 5, CancellationToken cancellationToken = default) =>
        _executor.RunAsync(
            "shutdown.exe",
            $"/r /t {Math.Clamp(delaySeconds, 0, 60)} /c \"SLT Full Test: reiniciando para executar diagnóstico pré-boot.\"",
            cancellationToken);

    public string WriteWinReOfflineScript(DiagnosticPlan plan)
    {
        _paths.EnsureDirectories();
        var scriptPath = Path.Combine(_paths.WinReOfflineDirectory, $"offline-{plan.SessionId}.cmd");
        var logPath = Path.Combine(_paths.GetSessionDirectory(plan.SessionId), "winre-offline.log");
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine($"echo [SLT Full Test WinRE Offline] Sessao {plan.SessionId} >> \"{logPath}\"");
        sb.AppendLine("echo Verificando integridade offline do Windows (SFC e DISM)... >> \"" + logPath + "\"");
        sb.AppendLine("sfc /scannow /offbootdir=C:\\ /offwindir=C:\\Windows >> \"" + logPath + "\" 2>&1");
        sb.AppendLine("dism /Image:C:\\ /Cleanup-Image /RestoreHealth >> \"" + logPath + "\" 2>&1");
        if (plan.RunAntivirus)
        {
            var clam = Path.Combine(_paths.GetEngineDirectory("clamav"), "clamscan.exe");
            sb.AppendLine($"if exist \"{clam}\" (");
            sb.AppendLine($"  \"{clam}\" -r --infected C:\\Users C:\\Windows\\Temp >> \"{logPath}\" 2>&1");
            sb.AppendLine(")");
        }
        sb.AppendLine("echo [SLT Full Test WinRE Offline] Concluido. >> \"" + logPath + "\"");
        SessionJournal.WriteAllTextWriteThrough(scriptPath, sb.ToString());
        return scriptPath;
    }
}
