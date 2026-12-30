using System.Text;

namespace SltFullTest.Core;

public sealed class DiagnosticSessionOrchestrator
{
    private readonly AppPaths _paths;
    private readonly SessionJournal _journal;
    private readonly PreBootScheduler _scheduler;
    private readonly EngineProvisioner _provisioner;
    private readonly QuarantineManager _quarantine;
    private readonly ISystemCommandExecutor _executor;

    public DiagnosticSessionOrchestrator(
        AppPaths paths,
        SessionJournal journal,
        PreBootScheduler scheduler,
        EngineProvisioner provisioner,
        QuarantineManager quarantine,
        ISystemCommandExecutor? executor = null)
    {
        _paths = paths;
        _journal = journal;
        _scheduler = scheduler;
        _provisioner = provisioner;
        _quarantine = quarantine;
        _executor = executor ?? new WindowsSystemCommandExecutor();
    }

    public async Task<SessionState> ExecuteSessionAsync(
        SessionState initialState,
        bool isPreBootExecution,
        Action<SessionState, string>? onStateUpdated = null,
        CancellationToken cancellationToken = default)
    {
        var state = initialState;

        // GARANTIA ZERO BOOT-LOOP: desarma o gatilho pré-boot IMEDIATAMENTE antes de qualquer teste!
        if (isPreBootExecution)
        {
            await _scheduler.DisarmPreBootTriggersAsync(state.SessionId, cancellationToken);
        }

        state = state with
        {
            Status = SessionStatus.Running,
            StartedAtUtc = DateTimeOffset.UtcNow,
            TriggerDisarmed = true,
            LastCheckpoint = new SessionCheckpoint
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Stage = "Iniciando bateria de diagnóstico",
                ProgressPercent = 0,
                Detail = isPreBootExecution ? "Modo pré-boot ativo (gatilho desarmado)" : "Modo online ativo"
            }
        };
        _journal.SaveStateAtomic(state);
        _journal.AppendLog(state.SessionId, "INFO", "SESSION_START", "Sessão iniciada com proteção anti boot-loop.");
        onStateUpdated?.Invoke(state, "Iniciando sessão de diagnóstico...");

        var ramEngine = new RamTestEngine();
        var cpuEngine = new CpuTestEngine(_provisioner, _executor);
        var gpuEngine = new GpuTestEngine(_provisioner, _executor);
        var storageEngine = new StorageTestEngine(_provisioner, _executor);
        var systemEngine = new SystemIntegrityEngine(_executor);
        var avEngine = new AntivirusEngine(_paths, _provisioner, _quarantine, _executor);

        var enabledTests = state.Plan.EnabledTests();
        var results = state.Results.ToList();
        var threats = state.Threats.ToList();

        foreach (var kind in enabledTests)
        {
            cancellationToken.ThrowIfCancellationRequested();

            int idx = results.FindIndex(r => r.Kind == kind);
            if (idx < 0)
            {
                results.Add(new TestResultRecord
                {
                    Kind = kind,
                    DisplayName = CrashPostMortemAnalyzer.FormatTestName(kind),
                    Outcome = TestOutcome.Running,
                    StartedAtUtc = DateTimeOffset.UtcNow
                });
                idx = results.Count - 1;
            }
            else
            {
                results[idx] = results[idx] with
                {
                    Outcome = TestOutcome.Running,
                    StartedAtUtc = DateTimeOffset.UtcNow,
                    Summary = "Em execução..."
                };
            }

            state = UpdateCheckpoint(state, results, threats, kind, $"Executando {CrashPostMortemAnalyzer.FormatTestName(kind)}", 0, "Iniciado");
            _journal.AppendLog(state.SessionId, "INFO", "TEST_START", $"Iniciando {kind}", kind, 0);
            onStateUpdated?.Invoke(state, $"Iniciando {CrashPostMortemAnalyzer.FormatTestName(kind)}...");

            void Report(ProgressUpdate u)
            {
                results[idx] = results[idx] with { ProgressPercent = u.Percent, Summary = u.Stage };
                state = UpdateCheckpoint(state, results, threats, kind, u.Stage, u.Percent, u.Detail);
                _journal.AppendLog(state.SessionId, "INFO", "PROGRESS", $"{u.Stage}: {u.Detail}", kind, u.Percent);
                onStateUpdated?.Invoke(state, $"{CrashPostMortemAnalyzer.FormatTestName(kind)} — {u.Stage} ({u.Percent:F0}%)");
            }

            try
            {
                TestResultRecord testResult;
                switch (kind)
                {
                    case TestKind.Ram:
                        testResult = await ramEngine.RunAsync(state.Plan, Report, cancellationToken);
                        break;
                    case TestKind.Cpu:
                        testResult = await cpuEngine.RunAsync(state.Plan, Report, cancellationToken);
                        break;
                    case TestKind.Gpu:
                        testResult = await gpuEngine.RunAsync(state.Plan, Report, cancellationToken);
                        break;
                    case TestKind.Storage:
                        testResult = await storageEngine.RunAsync(state.Plan, Report, cancellationToken);
                        break;
                    case TestKind.SystemIntegrity:
                        testResult = await systemEngine.RunAsync(state.Plan, Report, cancellationToken);
                        break;
                    case TestKind.Antivirus:
                        var (avResult, found) = await avEngine.RunScanAsync(state.Plan, Report, cancellationToken);
                        testResult = avResult;
                        threats.AddRange(found);
                        break;
                    default:
                        throw new NotSupportedException($"Teste desconhecido: {kind}");
                }

                results[idx] = testResult;
                state = UpdateCheckpoint(state, results, threats, kind, "Teste concluído", 100, testResult.Summary);
                _journal.AppendLog(state.SessionId, testResult.Outcome == TestOutcome.Failed ? "ERROR" : "INFO", "TEST_END", testResult.Summary, kind, 100);
                onStateUpdated?.Invoke(state, $"{testResult.DisplayName}: {testResult.Summary}");
            }
            catch (OperationCanceledException)
            {
                results[idx] = results[idx] with
                {
                    Outcome = TestOutcome.Skipped,
                    FinishedAtUtc = DateTimeOffset.UtcNow,
                    Summary = "Cancelado pelo usuário."
                };
                state = state with { Status = SessionStatus.Cancelled, FinishedAtUtc = DateTimeOffset.UtcNow, Results = results, Threats = threats };
                _journal.SaveStateAtomic(state);
                _journal.AppendLog(state.SessionId, "WARN", "CANCELLED", "Sessão cancelada pelo usuário.", kind);
                return state;
            }
            catch (Exception ex)
            {
                results[idx] = results[idx] with
                {
                    Outcome = TestOutcome.Failed,
                    FinishedAtUtc = DateTimeOffset.UtcNow,
                    Summary = $"Erro interno ao executar teste: {ex.Message}",
                    Details = ex.ToString()
                };
                state = UpdateCheckpoint(state, results, threats, kind, "Exceção capturada", 100, ex.Message);
                _journal.AppendLog(state.SessionId, "ERROR", "TEST_ERROR", ex.Message, kind, 100);
            }
        }

        state = state with
        {
            Status = SessionStatus.Completed,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            Results = results,
            Threats = threats,
            LastCheckpoint = new SessionCheckpoint
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Stage = "Sessão concluída",
                ProgressPercent = 100,
                Detail = "Todos os testes selecionados finalizaram."
            }
        };
        _journal.SaveStateAtomic(state);
        _journal.AppendLog(state.SessionId, "INFO", "SESSION_COMPLETED", "Sessão concluída integralmente.");
        onStateUpdated?.Invoke(state, "Diagnóstico concluído!");
        return state;
    }

    private SessionState UpdateCheckpoint(
        SessionState current,
        List<TestResultRecord> results,
        List<ThreatFinding> threats,
        TestKind active,
        string stage,
        double pct,
        string detail)
    {
        var (_, freeMb) = HardwareProbe.GetMemoryMegabytes();
        var next = current with
        {
            Results = results.ToList(),
            Threats = threats.ToList(),
            LastCheckpoint = new SessionCheckpoint
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                ActiveTest = active,
                Stage = stage,
                ProgressPercent = Math.Clamp(pct, 0, 100),
                Detail = detail,
                CpuTempC = HardwareProbe.TryReadAcpiTemperatureCelsius(),
                FreeRamMb = freeMb
            }
        };
        _journal.SaveStateAtomic(next);
        return next;
    }

    public static string BuildMarkdownReport(SessionState state)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Relatório SLT Full Test — Sessão `{state.SessionId}`");
        sb.AppendLine();
        sb.AppendLine($"- **Computador:** {state.MachineName} ({state.OsVersion})");
        sb.AppendLine($"- **Status:** {state.Status}");
        sb.AppendLine($"- **Modo:** {state.Plan.Mode}");
        sb.AppendLine($"- **Criado em (UTC):** {state.CreatedAtUtc:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- **Atualização do Antivírus:** {state.AntivirusUpdateStatus}");
        sb.AppendLine();

        if (state.CrashDiagnosis is { WasInterrupted: true } crash)
        {
            sb.AppendLine("## Diagnóstico de Queda / Interrupção");
            sb.AppendLine($"- **Título:** {crash.Title}");
            sb.AppendLine($"- **Causa Provável:** {crash.ProbableCause}");
            sb.AppendLine($"- **Último ponto salvo:** {crash.LastKnownStage}");
            sb.AppendLine("- **Passos recomendados:**");
            foreach (var step in crash.NextSteps)
                sb.AppendLine($"  1. {step}");
            sb.AppendLine();
        }

        sb.AppendLine("## Resultados dos Testes");
        foreach (var r in state.Results)
        {
            sb.AppendLine($"### {r.DisplayName} — `{r.Outcome}`");
            sb.AppendLine($"- **Motor:** {r.EngineUsed}");
            sb.AppendLine($"- **Resumo:** {r.Summary}");
            if (!string.IsNullOrWhiteSpace(r.Details))
                sb.AppendLine($"- **Detalhes:**\n```\n{r.Details}\n```");
            if (r.Recommendations.Count > 0)
            {
                sb.AppendLine("- **Recomendações:**");
                foreach (var rec in r.Recommendations)
                    sb.AppendLine($"  - {rec}");
            }
            sb.AppendLine();
        }

        if (state.Threats.Count > 0)
        {
            sb.AppendLine("## Ameaças Detectadas");
            foreach (var t in state.Threats)
                sb.AppendLine($"- `{t.ThreatName}` ({t.Engine}) — `{t.FilePath}` · Ação: `{t.Action}` · SHA-256: `{t.Sha256}`");
        }

        return sb.ToString();
    }
}
