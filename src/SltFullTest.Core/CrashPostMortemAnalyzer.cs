using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Text.RegularExpressions;

namespace SltFullTest.Core;

public interface ISystemCrashEvidenceProvider
{
    IReadOnlyList<SystemCrashEvidence> CollectEvidenceSince(DateTimeOffset sinceUtc);
}

public sealed class WindowsSystemCrashEvidenceProvider : ISystemCrashEvidenceProvider
{
    public IReadOnlyList<SystemCrashEvidence> CollectEvidenceSince(DateTimeOffset sinceUtc)
    {
        var list = new List<SystemCrashEvidence>();

        // 1) Consulta Event Log do Windows (Kernel-Power 41, BugCheck 1001, WHEA-Logger, MemoryDiagnostics-Results)
        try
        {
            var iso = sinceUtc.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            var query = $"*[System[TimeCreated[@SystemTime>='{iso}'] and ((Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001) or (Provider[@Name='Microsoft-Windows-WHEA-Logger']) or (Provider[@Name='Microsoft-Windows-MemoryDiagnostics-Results']))]]";
            var logQuery = new EventLogQuery("System", PathType.LogName, query) { ReverseDirection = true };
            using var reader = new EventLogReader(logQuery);
            int count = 0;
            while (count < 25)
            {
                using var evt = reader.ReadEvent();
                if (evt is null) break;
                count++;
                var desc = "";
                try { desc = evt.FormatDescription() ?? ""; } catch { desc = $"Evento {evt.Id} de {evt.ProviderName}"; }
                var bugCheck = ExtractBugCheckCode(desc);
                list.Add(new SystemCrashEvidence
                {
                    TimestampUtc = evt.TimeCreated?.ToUniversalTime() ?? DateTimeOffset.UtcNow,
                    Source = evt.ProviderName ?? "System",
                    EventId = evt.Id,
                    Description = desc.Length > 420 ? desc[..420] + "…" : desc,
                    BugCheckCode = bugCheck
                });
            }
        }
        catch
        {
            // Sem acesso ao Event Log em ambientes restritos
        }

        // 2) Verifica Minidumps criados na janela da sessão
        try
        {
            var dumpDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Minidump");
            if (Directory.Exists(dumpDir))
            {
                foreach (var file in Directory.GetFiles(dumpDir, "*.dmp"))
                {
                    var info = new FileInfo(file);
                    if (info.LastWriteTimeUtc >= sinceUtc.UtcDateTime.AddMinutes(-1))
                    {
                        list.Add(new SystemCrashEvidence
                        {
                            TimestampUtc = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero),
                            Source = "Windows Minidump",
                            EventId = 0,
                            Description = $"Minidump de Tela Azul gravado durante o teste ({info.Name}, {info.Length / 1024} KB).",
                            MinidumpPath = file
                        });
                    }
                }
            }
        }
        catch { }

        return list.OrderByDescending(e => e.TimestampUtc).ToList();
    }

    public static string? ExtractBugCheckCode(string text)
    {
        var m = Regex.Match(text, @"0x[0-9a-fA-F]{8}");
        return m.Success ? m.Value : null;
    }
}

public sealed class CrashPostMortemAnalyzer
{
    private readonly ISystemCrashEvidenceProvider _evidenceProvider;

    public CrashPostMortemAnalyzer(ISystemCrashEvidenceProvider? evidenceProvider = null)
    {
        _evidenceProvider = evidenceProvider ?? new WindowsSystemCrashEvidenceProvider();
    }

    public SessionState ReconcileAfterReboot(SessionState session, IReadOnlyList<JournalEntry> journal)
    {
        if (session.Status is SessionStatus.Completed or SessionStatus.Cancelled)
            return session;

        // Se a sessão ficou presa em RUNNING (ou ARMED com checkpoints gravados), houve queda/BSOD/desligamento no meio!
        bool started = session.Status == SessionStatus.Running || session.StartedAtUtc.HasValue || journal.Any(j => j.Category == "TEST_START");
        if (!started)
            return session;

        var windowStart = (session.StartedAtUtc ?? session.CreatedAtUtc).AddMinutes(-2);
        var evidences = _evidenceProvider.CollectEvidenceSince(windowStart).ToList();

        var lastEntry = journal.LastOrDefault();
        var interruptedTest = session.LastCheckpoint?.ActiveTest
            ?? session.Results.FirstOrDefault(r => r.Outcome == TestOutcome.Running)?.Kind
            ?? lastEntry?.Test;

        var lastStage = session.LastCheckpoint?.Stage
            ?? lastEntry?.Message
            ?? "Etapa anterior não finalizada";

        var lastHeartbeat = session.LastCheckpoint?.TimestampUtc ?? lastEntry?.TimestampUtc;
        var hasBugCheck = evidences.Any(e => !string.IsNullOrWhiteSpace(e.BugCheckCode) || !string.IsNullOrWhiteSpace(e.MinidumpPath));
        var hasKernelPower41 = evidences.Any(e => e.EventId == 41);
        var hasWhea = evidences.Any(e => e.Source.Contains("WHEA", StringComparison.OrdinalIgnoreCase));

        var (probableCause, nextSteps) = BuildDiagnosis(interruptedTest, lastStage, hasBugCheck, hasKernelPower41, hasWhea, evidences);

        var updatedResults = session.Results.Select(r =>
            r.Outcome == TestOutcome.Running || (interruptedTest.HasValue && r.Kind == interruptedTest.Value && r.Outcome == TestOutcome.Pending)
                ? r with
                {
                    Outcome = TestOutcome.Interrupted,
                    FinishedAtUtc = lastHeartbeat ?? DateTimeOffset.UtcNow,
                    Summary = "Interrompido por reinício inesperado ou desligamento durante este teste.",
                    Details = $"{r.Details}\nÚltimo ponto salvo antes da queda: {lastStage}".Trim(),
                    Recommendations = nextSteps.ToList()
                }
                : r).ToList();

        var report = new CrashDiagnosisReport
        {
            WasInterrupted = true,
            Title = interruptedTest.HasValue
                ? $"Falha crítica durante o teste de {FormatTestName(interruptedTest.Value)}"
                : "Sessão de diagnóstico interrompida por reinício inesperado",
            ProbableCause = probableCause,
            InterruptedTest = interruptedTest,
            LastKnownStage = lastStage,
            LastHeartbeatUtc = lastHeartbeat,
            SystemEvidences = evidences,
            NextSteps = nextSteps
        };

        return session with
        {
            Status = SessionStatus.InterruptedCrash,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            Results = updatedResults,
            CrashDiagnosis = report
        };
    }

    private static (string Cause, List<string> Steps) BuildDiagnosis(
        TestKind? test,
        string lastStage,
        bool hasBugCheck,
        bool hasKernelPower41,
        bool hasWhea,
        List<SystemCrashEvidence> evidences)
    {
        var bugCode = evidences.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.BugCheckCode))?.BugCheckCode;
        var steps = new List<string>();

        if (test == TestKind.Ram)
        {
            var cause = hasBugCheck
                ? $"O PC sofreu Tela Azul ({bugCode ?? "BSOD"}) exatamente durante o teste de Memória RAM ({lastStage}). Isso aponta fortemente para instabilidade elétrica, módulo defeituoso, mau contato ou combinação incompatível de pentes de RAM (bit-flips)."
                : $"O computador reiniciou ou desligou abruptamente durante o teste de Memória RAM ({lastStage}). Forte indício de erro físico na RAM ou na controladora de memória.";
            steps.Add("Desligue o PC da tomada, remova os pentes de RAM e limpe os contatos com álcool isopropílico/borracha branca.");
            steps.Add("Teste apenas 1 pente de RAM por vez no slot principal e repita somente o Teste de Memória RAM para isolar o módulo defeituoso.");
            steps.Add("Entre na BIOS/UEFI, carregue 'Load Optimized Defaults' (JEDEC padrão, sem XMP/overclock) e confirme tensão e frequência estáveis.");
            steps.Add("Execute também o Diagnóstico de Memória do Windows em modo Estendido ou Memtest86+ por 2+ passadas completas.");
            return (cause, steps);
        }

        if (test == TestKind.Cpu)
        {
            var cause = hasWhea
                ? $"Erro de hardware WHEA detectado durante o estresse de CPU ({lastStage}). Indica instabilidade térmica, subvoltagem/overclock ou falha no processador/VRM."
                : $"Queda/reinício abrupto durante o estresse de CPU ({lastStage}). Causas mais prováveis: superaquecimento do processador, VRM da placa-mãe ou fonte de alimentação (PSU) insuficiente sob carga.";
            steps.Add("Verifique a temperatura da CPU, rotação do cooler e estado da pasta térmica.");
            steps.Add("Desative overclock/undervolt na BIOS e teste com valores padrão de fábrica.");
            steps.Add("Inspecione a fonte de alimentação (tensões 12V/5V/3.3V) e cabos EPS 4/8 pinos da placa-mãe.");
            return (cause, steps);
        }

        if (test == TestKind.Gpu)
        {
            var cause = $"O sistema falhou ou reiniciou durante o teste de GPU ({lastStage}). Pode indicar driver de vídeo instável, defeito na VRAM/chip gráfico ou queda de tensão da fonte sob carga gráfica.";
            steps.Add("Atualize ou faça instalação limpa do driver oficial da GPU (Intel, AMD ou NVIDIA).");
            steps.Add("Monitore temperaturas da GPU e verifique cabos de alimentação PCIe e a potência real da fonte.");
            steps.Add("Se houver GPU dedicada, teste temporariamente no vídeo integrado (ou vice-versa) para isolar a placa.");
            return (cause, steps);
        }

        if (test == TestKind.Storage)
        {
            var cause = $"Interrupção inesperada durante a leitura/verificação de armazenamento ({lastStage}). Pode indicar setores defeituosos graves, cabo SATA/NVMe frouxo ou controladora de disco travando.";
            steps.Add("Faça backup imediato dos arquivos importantes antes de novos testes intensivos no disco.");
            steps.Add("Verifique cabos SATA/alimentação ou reencaixe o SSD M.2 e consulte os atributos S.M.A.R.T. na aba de Resultados.");
            steps.Add("Execute CHKDSK /f no próximo reinício para isolar setores problemáticos.");
            return (cause, steps);
        }

        if (test == TestKind.SystemIntegrity)
        {
            var cause = $"O computador reiniciou durante a verificação/reparo de integridade do Windows ({lastStage}). Corrupção grave de arquivos do sistema ou instabilidade de RAM/disco durante leitura do Component Store.";
            steps.Add("Rode primeiro o Teste de Memória RAM e o Teste de Armazenamento isoladamente antes de tentar reparar o Windows novamente.");
            steps.Add("Se o hardware estiver íntegro, repita o reparo DISM/SFC ou utilize o modo WinRE Offline.");
            return (cause, steps);
        }

        if (test == TestKind.Antivirus)
        {
            var cause = $"O sistema foi interrompido durante a varredura antivírus ({lastStage}). Pode ocorrer por conflito de driver de filtro de arquivo, superaquecimento em varredura longa ou erro de disco/RAM durante leitura em massa.";
            steps.Add("Verifique se o teste de RAM e o S.M.A.R.T. dos discos estão sem erros antes de repetir a varredura completa.");
            steps.Add("Use o modo Pré-Boot/WinRE Offline para evitar conflito com drivers de filtro ativos no Windows.");
            return (cause, steps);
        }

        var genericCause = hasBugCheck
            ? $"O Windows registrou Tela Azul ({bugCode ?? "BugCheck"}) antes da conclusão da sessão (último ponto: {lastStage})."
            : hasKernelPower41
                ? $"Evento Kernel-Power 41 (desligamento ou reinício sem encerramento limpo) registrado durante a sessão (último ponto: {lastStage})."
                : $"A sessão não gravou o marcador de conclusão (último ponto salvo: {lastStage}). O computador provavelmente desligou ou reiniciou de forma abrupta.";

        steps.Add("Confira as evidências de evento do Windows (Kernel-Power 41 / BugCheck / Minidump) listadas neste relatório.");
        steps.Add("Execute os testes individualmente (começando por Memória RAM e Armazenamento) para isolar o componente causador.");
        steps.Add("Verifique estabilidade elétrica (fonte, cabo de força, filtro de linha) e temperaturas internas.");
        return (genericCause, steps);
    }

    public static string FormatTestName(TestKind kind) => kind switch
    {
        TestKind.Ram => "Memória RAM",
        TestKind.Cpu => "Processador (CPU)",
        TestKind.Gpu => "Placa de Vídeo (GPU)",
        TestKind.Storage => "Armazenamento (Discos)",
        TestKind.SystemIntegrity => "Integridade do Sistema Windows",
        TestKind.Antivirus => "Antivírus Completo",
        _ => kind.ToString()
    };
}
