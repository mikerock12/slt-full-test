using SltFullTest.Core;

namespace SltFullTest.Runner;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? sessionId = null;
        string? customRoot = null;
        bool interactive = false;
        bool noReboot = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i].ToLowerInvariant())
            {
                case "--session" when i + 1 < args.Length:
                    sessionId = args[++i];
                    break;
                case "--root" when i + 1 < args.Length:
                    customRoot = args[++i];
                    break;
                case "--interactive":
                    interactive = true;
                    break;
                case "--no-reboot":
                    noReboot = true;
                    break;
            }
        }

        var paths = new AppPaths(customRoot);
        paths.EnsureDirectories();
        var journal = new SessionJournal(paths);
        var executor = new WindowsSystemCommandExecutor();
        var scheduler = new PreBootScheduler(paths, journal, executor);
        var provisioner = new EngineProvisioner(paths);
        var quarantine = new QuarantineManager(paths);

        Console.Title = "SLT Full Test — Diagnóstico Pré-Boot";
        WriteBanner();

        var state = !string.IsNullOrWhiteSpace(sessionId)
            ? journal.LoadState(sessionId)
            : journal.LoadLatestSession();

        if (state is null)
        {
            Console.WriteLine("[AVISO] Nenhuma sessão pendente encontrada. Desarmando gatilhos preventivamente...");
            await scheduler.DisarmPreBootTriggersAsync();
            return 2;
        }

        Console.WriteLine($"Sessão: {state.SessionId} | Modo: {state.Plan.Mode} | Testes: {string.Join(", ", state.Plan.EnabledTests())}");
        Console.WriteLine("Desarmando gatilhos pré-boot antes de iniciar (proteção anti boot-loop)...");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            Console.WriteLine("\n[AVISO] Cancelamento solicitado pelo usuário...");
            cts.Cancel();
        };

        var orchestrator = new DiagnosticSessionOrchestrator(paths, journal, scheduler, provisioner, quarantine, executor);
        var finalState = await orchestrator.ExecuteSessionAsync(
            state,
            isPreBootExecution: true,
            onStateUpdated: (_, msg) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}"),
            cancellationToken: cts.Token);

        Console.WriteLine();
        Console.WriteLine($"=== SESSÃO FINALIZADA: {finalState.Status} ===");
        foreach (var r in finalState.Results)
            Console.WriteLine($" - {r.DisplayName}: {r.Outcome} | {r.Summary}");

        if (!noReboot && !interactive && finalState.Plan.AutoRebootAfterPreBootTests && finalState.Plan.Mode == PreBootMode.PreLogonSystem)
        {
            Console.WriteLine("Reiniciando para abrir o resumo completo no Windows...");
            await scheduler.TriggerRebootAsync(delaySeconds: 5);
        }
        else if (interactive)
        {
            Console.WriteLine("Diagnóstico concluído. Abrindo interface de resumo do SLT Full Test...");
        }

        return finalState.Status == SessionStatus.Completed ? 0 : 1;
    }

    private static void WriteBanner()
    {
        Console.WriteLine("==================================================================");
        Console.WriteLine("  SLT FULL TEST — EXECUTOR PRÉ-BOOT (Smells Like Tech)");
        Console.WriteLine("  Logs gravados em disco em tempo real (WriteThrough / anti-queda)");
        Console.WriteLine("==================================================================");
    }
}
