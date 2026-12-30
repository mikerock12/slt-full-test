using System.Text.Json.Serialization;

namespace SltFullTest.Core;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TestKind
{
    Ram,
    Cpu,
    Gpu,
    Storage,
    SystemIntegrity,
    Antivirus
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PreBootMode
{
    /// <summary>Executa antes do login via tarefa SYSTEM ONSTARTUP com auto-desarme imediato e reinicia ao concluir.</summary>
    PreLogonSystem,
    /// <summary>Executa em janela fullscreen logo na abertura antes da área de trabalho com auto-desarme imediato.</summary>
    PreDesktopFullscreen,
    /// <summary>Agenda o Diagnóstico de Memória nativo do Windows (bcdedit /bootsequence {memdiag}) + pós-leitura.</summary>
    WindowsMemoryDiagnostic,
    /// <summary>Prepara script offline WinRE (reagentc /boottore) para DISM/SFC/ClamAV offline.</summary>
    WinReOffline
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionStatus
{
    Planned,
    Armed,
    Running,
    Completed,
    InterruptedCrash,
    Cancelled,
    Failed
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum TestOutcome
{
    Pending,
    Running,
    Passed,
    Warning,
    Failed,
    Interrupted,
    Skipped
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ThreatAction
{
    Pending,
    Quarantined,
    Deleted,
    AllowedIndefinitely,
    Restored
}

public sealed record DiagnosticPlan
{
    public string SessionId { get; init; } = GenerateSessionId();
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public PreBootMode Mode { get; init; } = PreBootMode.PreLogonSystem;
    public bool AutoRebootAfterPreBootTests { get; init; } = true;
    public bool RunRamTest { get; init; } = true;
    public int RamTargetMegabytes { get; init; } = 0; // 0 = auto (~70% da RAM disponível)
    public int RamPasses { get; init; } = 3;
    public bool ScheduleWindowsMemDiag { get; init; } = false;

    public bool RunCpuTest { get; init; } = true;
    public int CpuDurationSeconds { get; init; } = 60;

    public bool RunGpuTest { get; init; } = true;
    public int GpuDurationSeconds { get; init; } = 45;

    public bool RunStorageTest { get; init; } = true;
    public bool ScheduleChkdskOnBoot { get; init; } = false;

    public bool RunSystemIntegrity { get; init; } = true;
    public bool RepairSystemErrors { get; init; } = true;

    public bool RunAntivirus { get; init; } = true;
    public bool UpdateAntivirusBeforeReboot { get; init; } = true;
    public bool AutoQuarantineDetectedThreats { get; init; } = false;
    public List<string> AntivirusScanPaths { get; init; } = new();

    public IReadOnlyList<TestKind> EnabledTests()
    {
        var list = new List<TestKind>();
        if (RunRamTest) list.Add(TestKind.Ram);
        if (RunCpuTest) list.Add(TestKind.Cpu);
        if (RunGpuTest) list.Add(TestKind.Gpu);
        if (RunStorageTest) list.Add(TestKind.Storage);
        if (RunSystemIntegrity) list.Add(TestKind.SystemIntegrity);
        if (RunAntivirus) list.Add(TestKind.Antivirus);
        return list;
    }

    public static string GenerateSessionId() =>
        $"slt-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
}

public sealed record TestResultRecord
{
    public TestKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    public string EngineUsed { get; init; } = "";
    public TestOutcome Outcome { get; init; } = TestOutcome.Pending;
    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? FinishedAtUtc { get; init; }
    public double ProgressPercent { get; init; }
    public string Summary { get; init; } = "";
    public string Details { get; init; } = "";
    public List<string> Recommendations { get; init; } = new();
    public Dictionary<string, string> Metrics { get; init; } = new();
}

public sealed record SessionCheckpoint
{
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public TestKind? ActiveTest { get; init; }
    public string Stage { get; init; } = "";
    public double ProgressPercent { get; init; }
    public string Detail { get; init; } = "";
    public double? CpuTempC { get; init; }
    public long? FreeRamMb { get; init; }
}

public sealed record ThreatFinding
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string FilePath { get; init; } = "";
    public string ThreatName { get; init; } = "";
    public string Engine { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long FileSizeBytes { get; init; }
    public DateTimeOffset DetectedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public ThreatAction Action { get; init; } = ThreatAction.Pending;
    public string? QuarantineId { get; init; }
    public string Notes { get; init; } = "";
}

public sealed record SessionState
{
    public string SessionId { get; init; } = "";
    public DiagnosticPlan Plan { get; init; } = new();
    public SessionStatus Status { get; init; } = SessionStatus.Planned;
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAtUtc { get; init; }
    public DateTimeOffset? FinishedAtUtc { get; init; }
    public bool TriggerDisarmed { get; init; }
    public string MachineName { get; init; } = Environment.MachineName;
    public string OsVersion { get; init; } = Environment.OSVersion.VersionString;
    public string AntivirusUpdateStatus { get; init; } = "Não executado";
    public SessionCheckpoint? LastCheckpoint { get; init; }
    public List<TestResultRecord> Results { get; init; } = new();
    public List<ThreatFinding> Threats { get; init; } = new();
    public CrashDiagnosisReport? CrashDiagnosis { get; init; }
}

public sealed record JournalEntry
{
    public DateTimeOffset TimestampUtc { get; init; } = DateTimeOffset.UtcNow;
    public string Level { get; init; } = "INFO";
    public string Category { get; init; } = "SESSION";
    public string Message { get; init; } = "";
    public TestKind? Test { get; init; }
    public double? ProgressPercent { get; init; }
}

public sealed record QuarantineRecord
{
    public string QuarantineId { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string OriginalPath { get; init; } = "";
    public string VaultFilePath { get; init; } = "";
    public string ThreatName { get; init; } = "";
    public string Engine { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long OriginalSizeBytes { get; init; }
    public DateTimeOffset QuarantinedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public bool IsActive { get; init; } = true;
    public string StatusNote { get; init; } = "Em quarentena (isolado com cabeçalho neutro .sltq)";
}

public sealed record AllowlistRecord
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];
    public string Sha256 { get; init; } = "";
    public string FilePath { get; init; } = "";
    public string Reason { get; init; } = "Permitido indefinidamente pelo usuário";
    public DateTimeOffset AllowedAtUtc { get; init; } = DateTimeOffset.UtcNow;
}

public sealed record SystemCrashEvidence
{
    public DateTimeOffset TimestampUtc { get; init; }
    public string Source { get; init; } = "";
    public int EventId { get; init; }
    public string Description { get; init; } = "";
    public string? BugCheckCode { get; init; }
    public string? MinidumpPath { get; init; }
}

public sealed record CrashDiagnosisReport
{
    public bool WasInterrupted { get; init; }
    public string Title { get; init; } = "";
    public string ProbableCause { get; init; } = "";
    public TestKind? InterruptedTest { get; init; }
    public string LastKnownStage { get; init; } = "";
    public DateTimeOffset? LastHeartbeatUtc { get; init; }
    public List<SystemCrashEvidence> SystemEvidences { get; init; } = new();
    public List<string> NextSteps { get; init; } = new();
}

public sealed record OpenSourceEngineInfo
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Category { get; init; } = "";
    public string License { get; init; } = "";
    public string RepositoryUrl { get; init; } = "";
    public string GitHubRepo { get; init; } = "";
    public string AssetPattern { get; init; } = "";
    public string ExpectedBinaryRelativePath { get; init; } = "";
    public string Description { get; init; } = "";
    public bool IsBuiltInFallbackAvailable { get; init; } = true;
}

public sealed record HardwareSummary
{
    public string CpuName { get; init; } = "Desconhecido";
    public int LogicalProcessors { get; init; } = Environment.ProcessorCount;
    public long TotalRamMb { get; init; }
    public long FreeRamMb { get; init; }
    public List<string> RamModules { get; init; } = new();
    public List<string> GpuNames { get; init; } = new();
    public List<string> Disks { get; init; } = new();
    public string Motherboard { get; init; } = "Desconhecida";
    public string BiosVersion { get; init; } = "Desconhecida";
}
