using System.IO.Compression;
using System.Net;
using System.Text;
using SltFullTest.Core;
using Xunit;

namespace SltFullTest.Tests;

public sealed class SltFullTestCoreTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;

    public SltFullTestCoreTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "slt-full-test-xunit-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempRoot);
        _paths = new AppPaths(_tempRoot);
        _paths.EnsureDirectories();
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    [Fact]
    public void SessionJournal_RecoversValidEntries_WhenLastLineTruncatedByPowerLoss()
    {
        var journal = new SessionJournal(_paths);
        var plan = new DiagnosticPlan { SessionId = "slt-crash-test-1" };
        var state = new SessionState { SessionId = plan.SessionId, Plan = plan, Status = SessionStatus.Running };

        journal.SaveStateAtomic(state);
        journal.AppendLog(plan.SessionId, "INFO", "TEST_START", "Iniciando RAM", TestKind.Ram, 0);
        journal.AppendLog(plan.SessionId, "INFO", "PROGRESS", "Passada 2 Walking 1s", TestKind.Ram, 42);

        // Simula desligamento abrupto truncando a última linha no meio do JSON
        File.AppendAllText(_paths.GetSessionJournalFile(plan.SessionId), "{\"timestampUtc\":\"2026-12-30T10:00:00Z\",\"level\":\"INF");

        var loaded = journal.LoadLatestSession();
        Assert.NotNull(loaded);
        Assert.Equal(plan.SessionId, loaded!.SessionId);

        var entries = journal.ReadJournal(plan.SessionId);
        Assert.Equal(2, entries.Count);
        Assert.Equal(42, entries[1].ProgressPercent);
    }

    [Fact]
    public void CrashPostMortem_DiagnosesRamBsodInterruption_WithActionableSteps()
    {
        var fakeEvidence = new FakeCrashEvidenceProvider([
            new SystemCrashEvidence
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Source = "Microsoft-Windows-WER-SystemErrorReporting",
                EventId = 1001,
                Description = "BugCheck 0x0000003B (SYSTEM_SERVICE_EXCEPTION)",
                BugCheckCode = "0x0000003B"
            },
            new SystemCrashEvidence
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Source = "Microsoft-Windows-Kernel-Power",
                EventId = 41,
                Description = "O sistema foi reiniciado sem um desligamento correto."
            }
        ]);

        var analyzer = new CrashPostMortemAnalyzer(fakeEvidence);
        var runningState = new SessionState
        {
            SessionId = "slt-bsod-ram",
            Status = SessionStatus.Running,
            StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-3),
            LastCheckpoint = new SessionCheckpoint
            {
                TimestampUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
                ActiveTest = TestKind.Ram,
                Stage = "Passada 2/3 — Walking 1s/0s",
                ProgressPercent = 48
            },
            Results =
            [
                new TestResultRecord { Kind = TestKind.Ram, DisplayName = "Memória RAM", Outcome = TestOutcome.Running }
            ]
        };

        var reconciled = analyzer.ReconcileAfterReboot(runningState, []);
        Assert.Equal(SessionStatus.InterruptedCrash, reconciled.Status);
        Assert.NotNull(reconciled.CrashDiagnosis);
        Assert.True(reconciled.CrashDiagnosis!.WasInterrupted);
        Assert.Equal(TestKind.Ram, reconciled.CrashDiagnosis.InterruptedTest);
        Assert.Contains("0x0000003B", reconciled.CrashDiagnosis.ProbableCause);
        Assert.True(reconciled.CrashDiagnosis.NextSteps.Count >= 3);
        Assert.Equal(TestOutcome.Interrupted, reconciled.Results[0].Outcome);
    }

    [Fact]
    public void QuarantineManager_SupportsQuarantine_Restore_AllowIndefinitely_AndDelete()
    {
        var qm = new QuarantineManager(_paths);
        var sampleDir = Path.Combine(_tempRoot, "samples");
        Directory.CreateDirectory(sampleDir);
        var sampleFile = Path.Combine(sampleDir, "suspeito.bin");
        var originalBytes = Encoding.UTF8.GetBytes("PAYLOAD_DE_TESTE_SEGURO_SLT_1234567890");
        File.WriteAllBytes(sampleFile, originalBytes);
        var originalSha = QuarantineManager.ComputeSha256(sampleFile);

        // 1) Quarentena
        var rec = qm.QuarantineFile(sampleFile, "Test.Threat.Alpha", "ClamAV");
        Assert.False(File.Exists(sampleFile));
        Assert.True(File.Exists(rec.VaultFilePath));
        var vaultBytes = File.ReadAllBytes(rec.VaultFilePath);
        Assert.Equal("SLTQ01", Encoding.ASCII.GetString(vaultBytes, 0, 6));
        Assert.DoesNotContain("PAYLOAD_DE_TESTE", Encoding.UTF8.GetString(vaultBytes));

        // 2) Restaurar com integridade SHA-256
        var restoredPath = qm.RestoreFromQuarantine(rec.QuarantineId);
        Assert.Equal(Path.GetFullPath(sampleFile), restoredPath);
        Assert.True(File.Exists(sampleFile));
        Assert.Equal(originalSha, QuarantineManager.ComputeSha256(sampleFile));

        // 3) Permitir indefinidamente no dispositivo
        var allow = qm.AllowIndefinitely(sampleFile, originalSha, "Falso positivo confirmado");
        Assert.True(qm.IsAllowed(sampleFile, originalSha));
        Assert.True(qm.RevokeAllowlist(allow.Id));
        Assert.False(qm.IsAllowed(sampleFile, originalSha));

        // 4) Excluir permanentemente
        var rec2 = qm.QuarantineFile(sampleFile, "Test.Threat.Beta", "ClamAV");
        qm.DeletePermanently(sampleFile, rec2.QuarantineId);
        Assert.False(File.Exists(sampleFile));
        Assert.False(File.Exists(rec2.VaultFilePath));
    }

    [Fact]
    public async Task AntivirusEngine_DetectsMasqueradeAndRespectsAllowlistIndefinitely()
    {
        var scanDir = Path.Combine(_tempRoot, "scan-target");
        Directory.CreateDirectory(scanDir);
        var fakeMalware = Path.Combine(scanDir, "fatura.pdf.exe");
        File.WriteAllText(fakeMalware, "dummy executable text");

        var qm = new QuarantineManager(_paths);
        var prov = new EngineProvisioner(_paths);
        var exec = new FakeCommandExecutor();
        var av = new AntivirusEngine(_paths, prov, qm, exec);

        var plan = new DiagnosticPlan { AntivirusScanPaths = [scanDir] };
        var (res1, found1) = await av.RunScanAsync(plan, _ => { }, CancellationToken.None);

        Assert.Equal(TestOutcome.Failed, res1.Outcome);
        Assert.Single(found1);
        Assert.Equal("Heuristic.DoubleExtension.Masquerade", found1[0].ThreatName);

        // Permitir indefinidamente e re-escanear
        qm.AllowIndefinitely(fakeMalware, found1[0].Sha256, "Permitido pelo teste");
        var (res2, found2) = await av.RunScanAsync(plan, _ => { }, CancellationToken.None);
        Assert.Equal(TestOutcome.Passed, res2.Outcome);
        Assert.Empty(found2);
    }

    [Fact]
    public async Task PreBootScheduler_SchedulesAndDisarmsWithoutTouchingHost()
    {
        var journal = new SessionJournal(_paths);
        var exec = new FakeCommandExecutor();
        var scheduler = new PreBootScheduler(_paths, journal, exec);

        var plan = new DiagnosticPlan
        {
            Mode = PreBootMode.PreLogonSystem,
            ScheduleWindowsMemDiag = true,
            ScheduleChkdskOnBoot = true
        };

        var outcome = await scheduler.SchedulePreBootAsync(
            plan,
            @"C:\Program Files\SLT Full Test\SLT-Full-Test.exe",
            @"C:\Program Files\SLT Full Test\SltFullTest.Runner.exe",
            "Atualizado");

        Assert.True(outcome.Success);
        Assert.True(exec.RunOnceValues.ContainsKey(PreBootScheduler.PostRebootRunOnceName));
        Assert.Contains(exec.ExecutedCommands, c => c.Contains("schtasks.exe") && c.Contains("/SC ONSTART /RU SYSTEM"));
        Assert.Contains(exec.ExecutedCommands, c => c.Contains("bcdedit.exe") && c.Contains("{memdiag}"));

        await scheduler.DisarmPreBootTriggersAsync(plan.SessionId);
        Assert.Contains(exec.ExecutedCommands, c => c.Contains("schtasks.exe") && c.Contains("/Delete"));

        await scheduler.CancelScheduledSessionAsync(plan.SessionId);
        var loaded = journal.LoadState(plan.SessionId);
        Assert.Equal(SessionStatus.Cancelled, loaded!.Status);
    }

    [Fact]
    public async Task RamAndCpuEngines_DetectBitIndicesAndPassFastRun()
    {
        Assert.Equal(63, RamTestEngine.TryGetSingleBitIndex(0x8000000000000000UL));
        Assert.Equal(59, RamTestEngine.TryGetSingleBitIndex(0x0800000000000000UL));
        Assert.Null(RamTestEngine.TryGetSingleBitIndex(0x0000000000000003UL));
        Assert.Null(RamTestEngine.TryGetSingleBitIndex(0UL));

        var ramEngine = new RamTestEngine();
        var ramResult = await ramEngine.RunAsync(
            new DiagnosticPlan { RamTargetMegabytes = 64, RamPasses = 1 },
            _ => { },
            CancellationToken.None);
        Assert.Equal(TestOutcome.Passed, ramResult.Outcome);

        var d1 = CpuTestEngine.ComputeDeterministicIterationDigest(42);
        var d2 = CpuTestEngine.ComputeDeterministicIterationDigest(42);
        Assert.Equal(d1, d2);
    }

    [Fact]
    public async Task PortalUpdateChecker_ParsesPortalReleaseJsonAndComparesVersions()
    {
        Assert.True(SemanticVersionComparer.Compare("1.1.0", "1.0.0") > 0);
        Assert.True(SemanticVersionComparer.Compare("v1.0.0", "1.0.0") == 0);
        Assert.True(SemanticVersionComparer.Compare("0.9.9", "1.0.0") < 0);

        var handler = new FakeHttpMessageHandler(
            "{\"version\":\"v1.2.0\",\"name\":\"SLT-Full-Test-Setup-1.2.0.exe\",\"url\":\"https://github.com/mikerock12/slt-full-test/releases/download/v1.2.0/SLT-Full-Test-Setup-1.2.0.exe\",\"sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}");
        using var http = new HttpClient(handler);
        var checker = new PortalUpdateChecker(http);
        var info = await checker.CheckAsync("1.0.0");

        Assert.True(info.UpdateAvailable);
        Assert.Equal("1.2.0", info.LatestVersion);
        Assert.Equal("Portal Smells Like Tech", info.SourceName);
        Assert.Equal(64, info.Sha256!.Length);
    }

    [Fact]
    public void EngineCatalog_AndZipSlipGuard_ValidateCorrectly()
    {
        Assert.Contains(EngineCatalog.OfficialEngines, e => e.Id == "clamav" && e.GitHubRepo == "Cisco-Talos/clamav");
        Assert.Contains(EngineCatalog.OfficialEngines, e => e.Id == "memtest-vulkan" && e.GitHubRepo == "GpuZelenograd/memtest_vulkan");
        Assert.Contains(EngineCatalog.OfficialEngines, e => e.Id == "smartmontools");
        Assert.Contains(EngineCatalog.OfficialEngines, e => e.Id == "yara-x");

        var evilZip = Path.Combine(_tempRoot, "evil.zip");
        using (var z = ZipFile.Open(evilZip, ZipArchiveMode.Create))
        {
            var entry = z.CreateEntry("..\\..\\evil.txt");
            using var w = new StreamWriter(entry.Open());
            w.Write("nope");
        }

        Assert.Throws<InvalidDataException>(() => EngineProvisioner.ExtractZipSafe(evilZip, Path.Combine(_tempRoot, "extract")));
    }

    private sealed class FakeCrashEvidenceProvider(IReadOnlyList<SystemCrashEvidence> list) : ISystemCrashEvidenceProvider
    {
        public IReadOnlyList<SystemCrashEvidence> CollectEvidenceSince(DateTimeOffset sinceUtc) => list;
    }

    private sealed class FakeCommandExecutor : ISystemCommandExecutor
    {
        public List<string> ExecutedCommands { get; } = new();
        public Dictionary<string, string> RunOnceValues { get; } = new();

        public Task<CommandResult> RunAsync(string fileName, string arguments, CancellationToken cancellationToken = default, int timeoutSeconds = 60)
        {
            ExecutedCommands.Add($"{fileName} {arguments}");
            return Task.FromResult(new CommandResult(0, "OK", ""));
        }

        public void SetRunOnceValue(string name, string command) => RunOnceValues[name] = command;
        public void DeleteRunOnceValue(string name) => RunOnceValues.Remove(name);
    }

    private sealed class FakeHttpMessageHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
        }
    }
}
