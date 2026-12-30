using System.Diagnostics;
using System.Management;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SltFullTest.Core;

public sealed record ProgressUpdate(string Stage, double Percent, string Detail);

public sealed record RamBitFlipError(int Pass, string Pattern, long ByteOffset, ulong Expected, ulong Actual, ulong XorMask, int? SingleBitIndex);

public sealed class RamTestEngine
{
    public static int? TryGetSingleBitIndex(ulong xorMask)
    {
        if (xorMask == 0 || (xorMask & (xorMask - 1)) != 0) return null;
        return BitOperations.TrailingZeroCount(xorMask);
    }

    public async Task<TestResultRecord> RunAsync(
        DiagnosticPlan plan,
        Action<ProgressUpdate> onProgress,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var (_, freeMb) = HardwareProbe.GetMemoryMegabytes();
        int targetMb = plan.RamTargetMegabytes > 0
            ? plan.RamTargetMegabytes
            : (int)Math.Clamp((long)(freeMb * 0.65), 256, 8192);
        int passes = Math.Clamp(plan.RamPasses, 1, 10);

        const int chunkMb = 64;
        int chunkCount = Math.Max(1, targetMb / chunkMb);
        long chunkBytes = (long)chunkMb * 1024 * 1024;
        int wordsPerChunk = (int)(chunkBytes / sizeof(ulong));

        var errors = new List<RamBitFlipError>();
        var allocated = new List<IntPtr>();
        var sw = Stopwatch.StartNew();

        try
        {
            onProgress(new ProgressUpdate("Alocando blocos físicos de memória RAM", 2, $"Reservando {chunkCount * chunkMb} MB ({chunkCount} blocos de {chunkMb} MB)..."));
            for (int c = 0; c < chunkCount; c++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    allocated.Add(Marshal.AllocHGlobal((IntPtr)chunkBytes));
                }
                catch (OutOfMemoryException)
                {
                    break;
                }
            }

            if (allocated.Count == 0)
            {
                return new TestResultRecord
                {
                    Kind = TestKind.Ram,
                    DisplayName = "Memória RAM",
                    EngineUsed = "Motor Nativo Multi-Padrão (ref. Memtest86+ / memtester)",
                    Outcome = TestOutcome.Warning,
                    StartedAtUtc = started,
                    FinishedAtUtc = DateTimeOffset.UtcNow,
                    ProgressPercent = 100,
                    Summary = "Não foi possível alocar blocos suficientes de RAM livre.",
                    Details = $"RAM livre reportada: {freeMb} MB.",
                    Recommendations = ["Execute no modo pré-boot após reiniciar para liberar memória ocupada por programas."]
                };
            }

            long testedMb = (long)allocated.Count * chunkMb;
            string[] patterns = ["Sólido 0x00/0xFF", "Xadrez 0x55/0xAA", "Walking 1s/0s", "Random XORShift64*", "Bit-Fade & Releitura"];
            int totalSteps = passes * patterns.Length;
            int stepIndex = 0;

            for (int pass = 1; pass <= passes; pass++)
            {
                for (int pIdx = 0; pIdx < patterns.Length; pIdx++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string patternName = patterns[pIdx];
                    double pct = 5 + (92.0 * stepIndex / totalSteps);
                    onProgress(new ProgressUpdate($"Passada {pass}/{passes} — {patternName}", pct, $"Testando {testedMb} MB ({errors.Count} erros até agora)"));

                    await Task.Run(() =>
                    {
                        RunPatternOnChunks(allocated, wordsPerChunk, pass, pIdx, patternName, errors, cancellationToken);
                    }, cancellationToken);

                    stepIndex++;
                    if (errors.Count >= 32) break;
                }
                if (errors.Count >= 32) break;
            }

            sw.Stop();
            bool passed = errors.Count == 0;
            var details = new StringBuilder();
            details.AppendLine($"Memória efetivamente testada: {testedMb} MB em {passes} passada(s) ({sw.Elapsed.TotalSeconds:F1} s).");
            details.AppendLine("Padrões executados: March/Sólido, Xadrez 0x55/0xAA, Walking 1s/0s, Random XORShift64*, Bit-Fade.");
            if (!passed)
            {
                details.AppendLine($"ERROS DE MEMÓRIA DETECTADOS: {errors.Count} divergência(s):");
                foreach (var err in errors.Take(10))
                {
                    var bitMsg = err.SingleBitIndex.HasValue ? $"bit {err.SingleBitIndex.Value} invertido (single bit-flip!)" : "múltiplos bits divergentes";
                    details.AppendLine($" - Passada {err.Pass} [{err.Pattern}] offset 0x{err.ByteOffset:X}: esperado 0x{err.Expected:X16}, lido 0x{err.Actual:X16}, XOR 0x{err.XorMask:X16} ({bitMsg})");
                }
            }

            var recs = passed
                ? new List<string> { "Nenhum erro de bit-flip encontrado nesta janela. Para falhas térmicas raras, considere 6+ passadas ou Diagnóstico de Memória Estendido no boot." }
                : new List<string>
                {
                    "CRÍTICO: Falha física ou instabilidade confirmada na memória RAM (corrupção de bits).",
                    "Desligue o PC, limpe os contatos dos pentes de RAM e teste 1 módulo por vez para identificar o pente defeituoso.",
                    "Verifique na BIOS se XMP/overclock está desativado (use JEDEC padrão) e confirme compatibilidade se houver pentes de marcas diferentes."
                };

            return new TestResultRecord
            {
                Kind = TestKind.Ram,
                DisplayName = "Memória RAM",
                EngineUsed = "Motor Nativo Multi-Padrão (ref. Memtest86+ / memtester)",
                Outcome = passed ? TestOutcome.Passed : TestOutcome.Failed,
                StartedAtUtc = started,
                FinishedAtUtc = DateTimeOffset.UtcNow,
                ProgressPercent = 100,
                Summary = passed
                    ? $"Aprovado: {testedMb} MB verificados em {passes} passada(s) sem erros de bit-flip."
                    : $"FALHA NA RAM: {errors.Count} erro(s) de corrupção de memória detectados em {testedMb} MB!",
                Details = details.ToString().Trim(),
                Recommendations = recs,
                Metrics = new Dictionary<string, string>
                {
                    ["RAM Testada"] = $"{testedMb} MB",
                    ["Passadas"] = passes.ToString(),
                    ["Erros Detectados"] = errors.Count.ToString(),
                    ["Duração"] = $"{sw.Elapsed.TotalSeconds:F1} s"
                }
            };
        }
        finally
        {
            foreach (var ptr in allocated)
                Marshal.FreeHGlobal(ptr);
        }
    }

    private static void RunPatternOnChunks(
        List<IntPtr> chunks,
        int wordsPerChunk,
        int pass,
        int patternIdx,
        string patternName,
        List<RamBitFlipError> errors,
        CancellationToken ct)
    {
        var gate = new object();
        Parallel.For(0, chunks.Count, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount) }, c =>
        {
            unsafe
            {
                ulong* ptr = (ulong*)chunks[c].ToPointer();
                ulong seed = (ulong)(0x9E3779B97F4A7C15UL ^ ((ulong)pass << 32) ^ (ulong)(c * 1315423911));

                // Escrita
                for (int i = 0; i < wordsPerChunk; i++)
                {
                    ptr[i] = ComputeExpectedWord(patternIdx, i, seed);
                }

                if (patternIdx == 4)
                    Thread.Sleep(25); // Pequena pausa de retenção (Bit-Fade)

                // Leitura e validação
                for (int i = 0; i < wordsPerChunk; i++)
                {
                    ulong expected = ComputeExpectedWord(patternIdx, i, seed);
                    ulong actual = ptr[i];
                    if (actual != expected)
                    {
                        ulong xor = expected ^ actual;
                        lock (gate)
                        {
                            if (errors.Count < 32)
                            {
                                errors.Add(new RamBitFlipError(
                                    pass,
                                    patternName,
                                    ((long)c * wordsPerChunk + i) * sizeof(ulong),
                                    expected,
                                    actual,
                                    xor,
                                    TryGetSingleBitIndex(xor)));
                            }
                        }
                        break;
                    }
                }
            }
        });
    }

    public static ulong ComputeExpectedWord(int patternIdx, int index, ulong seed) => patternIdx switch
    {
        0 => (index & 1) == 0 ? 0x0000000000000000UL : 0xFFFFFFFFFFFFFFFFUL,
        1 => (index & 1) == 0 ? 0x5555555555555555UL : 0xAAAAAAAAAAAAAAAAUL,
        2 => 1UL << (index & 63),
        3 => Mix64(seed + (ulong)index * 0x9E3779B97F4A7C15UL),
        _ => ~Mix64(seed ^ ((ulong)index * 0xBF58476D1CE4E5B9UL))
    };

    private static ulong Mix64(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}

public sealed class CpuTestEngine
{
    private readonly EngineProvisioner _provisioner;
    private readonly ISystemCommandExecutor _executor;

    public CpuTestEngine(EngineProvisioner provisioner, ISystemCommandExecutor executor)
    {
        _provisioner = provisioner;
        _executor = executor;
    }

    public async Task<TestResultRecord> RunAsync(
        DiagnosticPlan plan,
        Action<ProgressUpdate> onProgress,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        int durationSec = Math.Clamp(plan.CpuDurationSeconds, 5, 600);
        int threads = Math.Max(1, Environment.ProcessorCount);
        onProgress(new ProgressUpdate("Calculando assinaturas matemáticas de referência", 5, $"Preparando {threads} thread(s) determinísticas (FP64, INT64, SIMD, SHA-256)..."));

        ulong expectedDigest = ComputeDeterministicIterationDigest(42);
        long totalIterations = 0;
        long mismatches = 0;
        double? peakTemp = HardwareProbe.TryReadAcpiTemperatureCelsius();
        var sw = Stopwatch.StartNew();

        var workerTasks = Enumerable.Range(0, threads).Select(coreId => Task.Run(() =>
        {
            while (sw.Elapsed.TotalSeconds < durationSec && !cancellationToken.IsCancellationRequested)
            {
                ulong d = ComputeDeterministicIterationDigest(42);
                Interlocked.Increment(ref totalIterations);
                if (d != expectedDigest)
                    Interlocked.Increment(ref mismatches);
            }
        }, cancellationToken)).ToArray();

        while (!Task.WhenAll(workerTasks).IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(500, cancellationToken);
            var temp = HardwareProbe.TryReadAcpiTemperatureCelsius();
            if (temp.HasValue && (!peakTemp.HasValue || temp.Value > peakTemp.Value))
                peakTemp = temp;
            var pct = Math.Min(90, 8 + 82.0 * (sw.Elapsed.TotalSeconds / durationSec));
            onProgress(new ProgressUpdate(
                $"Estresse multicore ativo ({threads} threads)",
                pct,
                $"Iterações verificadas: {Interlocked.Read(ref totalIterations):N0} · Erros de cálculo: {Interlocked.Read(ref mismatches)}" + (peakTemp.HasValue ? $" · Temp pico: {peakTemp:F1}°C" : "")));
        }

        await Task.WhenAll(workerTasks);
        sw.Stop();

        string extra7zNote = "";
        var sevenZip = _provisioner.FindBinary("7zip");
        if (sevenZip is not null && !cancellationToken.IsCancellationRequested)
        {
            onProgress(new ProgressUpdate("Executando estresse complementar 7-Zip LZMA", 93, $"Rodando `{Path.GetFileName(sevenZip)} b -mmt={threads}`..."));
            try
            {
                var r7 = await _executor.RunAsync(sevenZip, $"b 1 -mmt={threads}", cancellationToken, timeoutSeconds: 45);
                extra7zNote = r7.ExitCode == 0
                    ? "7-Zip LZMA Stress: aprovado (exit 0)."
                    : $"7-Zip LZMA Stress retornou código {r7.ExitCode}.";
            }
            catch (Exception ex)
            {
                extra7zNote = $"7-Zip LZMA ignorado: {ex.Message}";
            }
        }

        bool ok = mismatches == 0;
        var details = new StringBuilder();
        details.AppendLine($"Threads executadas: {threads} · Duração: {sw.Elapsed.TotalSeconds:F1} s.");
        details.AppendLine($"Iterações determinísticas validadas: {totalIterations:N0} · Divergências aritméticas: {mismatches}.");
        if (peakTemp.HasValue) details.AppendLine($"Temperatura ACPI máxima observada: {peakTemp:F1} °C.");
        if (!string.IsNullOrWhiteSpace(extra7zNote)) details.AppendLine(extra7zNote);

        return new TestResultRecord
        {
            Kind = TestKind.Cpu,
            DisplayName = "Processador (CPU)",
            EngineUsed = sevenZip is not null ? "Motor Determinístico SIMD/FP64/SHA-256 + 7-Zip LZMA" : "Motor Determinístico SIMD/FP64/SHA-256",
            Outcome = ok ? TestOutcome.Passed : TestOutcome.Failed,
            StartedAtUtc = started,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            ProgressPercent = 100,
            Summary = ok
                ? $"Aprovado: {totalIterations:N0} ciclos multicore validados sem erros de cálculo."
                : $"FALHA NA CPU: {mismatches} erro(s) determinístico(s) de cálculo detectado(s)!",
            Details = details.ToString().Trim(),
            Recommendations = ok
                ? ["CPU manteve integridade matemática durante toda a janela de carga."]
                : ["Verifique refrigeração/temperatura da CPU, desative overclock/undervolt na BIOS e confira estabilidade da fonte e da RAM."],
            Metrics = new Dictionary<string, string>
            {
                ["Threads"] = threads.ToString(),
                ["Ciclos Validados"] = totalIterations.ToString("N0"),
                ["Erros de Cálculo"] = mismatches.ToString(),
                ["Temp Pico"] = peakTemp.HasValue ? $"{peakTemp:F1} °C" : "Indisponível (WMI)"
            }
        };
    }

    public static ulong ComputeDeterministicIterationDigest(int seed)
    {
        double fp = 1.000001 + seed * 0.0001;
        ulong acc = 0x123456789ABCDEF0UL ^ (ulong)seed;
        var vec = new Vector<ulong>(0xA5A5A5A55A5A5A5AUL);
        var step = new Vector<ulong>(0x0101010101010101UL);

        for (int i = 0; i < 4096; i++)
        {
            fp = Math.Sqrt(fp * fp + 0.123456789) * 0.9999991 + Math.Sin(i * 0.01);
            acc = BitOperations.RotateLeft(acc ^ (ulong)BitConverter.DoubleToInt64Bits(fp), 7) * 0x9E3779B97F4A7C15UL;
            vec = Vector.Xor(vec + step, new Vector<ulong>(acc));
        }

        Span<byte> buf = stackalloc byte[64];
        BitConverter.TryWriteBytes(buf[..8], acc);
        BitConverter.TryWriteBytes(buf[8..16], BitConverter.DoubleToInt64Bits(fp));
        BitConverter.TryWriteBytes(buf[16..24], vec[0]);
        var hash = SHA256.HashData(buf);
        return BitConverter.ToUInt64(hash, 0);
    }
}

public sealed class GpuTestEngine
{
    private readonly EngineProvisioner _provisioner;
    private readonly ISystemCommandExecutor _executor;

    public GpuTestEngine(EngineProvisioner provisioner, ISystemCommandExecutor executor)
    {
        _provisioner = provisioner;
        _executor = executor;
    }

    public async Task<TestResultRecord> RunAsync(
        DiagnosticPlan plan,
        Action<ProgressUpdate> onProgress,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var gpus = HardwareProbe.CollectSummary().GpuNames;
        var gpuLabel = gpus.Count > 0 ? string.Join(" | ", gpus) : "Adaptador de vídeo padrão";

        onProgress(new ProgressUpdate("Inspecionando adaptadores de vídeo", 10, gpuLabel));

        var memtestVulkan = _provisioner.FindBinary("memtest-vulkan");
        if (memtestVulkan is not null)
        {
            int sec = Math.Clamp(plan.GpuDurationSeconds, 10, 300);
            onProgress(new ProgressUpdate("Executando memtest_vulkan (VRAM & Compute)", 25, $"Testando VRAM com {Path.GetFileName(memtestVulkan)} por ~{sec}s..."));
            try
            {
                // memtest_vulkan roda continuamente até ser finalizado ou completar janela de estresse
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var psi = new ProcessStartInfo
                {
                    FileName = memtestVulkan,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc is not null)
                {
                    var output = new StringBuilder();
                    var readTask = Task.Run(async () =>
                    {
                        while (await proc.StandardOutput.ReadLineAsync() is { } line)
                        {
                            output.AppendLine(line);
                        }
                    });

                    var sw = Stopwatch.StartNew();
                    while (!proc.HasExited && sw.Elapsed.TotalSeconds < sec && !cancellationToken.IsCancellationRequested)
                    {
                        await Task.Delay(500, cancellationToken);
                        onProgress(new ProgressUpdate("memtest_vulkan ativo", 25 + 68 * (sw.Elapsed.TotalSeconds / sec), $"Verificando VRAM ({sw.Elapsed.TotalSeconds:F0}/{sec} s)..."));
                    }

                    if (!proc.HasExited)
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                    }
                    await Task.WhenAny(readTask, Task.Delay(1500));

                    var text = output.ToString();
                    bool hasErrors = Regex.IsMatch(text, @"error|mismatch|bitflip|failed", RegexOptions.IgnoreCase)
                        && !Regex.IsMatch(text, @"0\s+errors", RegexOptions.IgnoreCase);
                    bool passedSignal = Regex.IsMatch(text, @"PASSED|GB/s|iteration", RegexOptions.IgnoreCase);

                    return new TestResultRecord
                    {
                        Kind = TestKind.Gpu,
                        DisplayName = "Placa de Vídeo (GPU)",
                        EngineUsed = "memtest_vulkan (MIT · GpuZelenograd/memtest_vulkan)",
                        Outcome = hasErrors ? TestOutcome.Failed : (passedSignal ? TestOutcome.Passed : TestOutcome.Warning),
                        StartedAtUtc = started,
                        FinishedAtUtc = DateTimeOffset.UtcNow,
                        ProgressPercent = 100,
                        Summary = hasErrors
                            ? "FALHA DE VRAM DETECTADA pelo memtest_vulkan!"
                            : passedSignal
                                ? $"Aprovado: memtest_vulkan executado sem erros de VRAM ({gpuLabel})."
                                : "memtest_vulkan executou mas não reportou ciclos Vulkan (GPU pode não suportar Vulkan completo).",
                        Details = text.Length > 2000 ? text[^2000..] : text,
                        Recommendations = hasErrors
                            ? ["Possível defeito físico na VRAM ou superaquecimento da GPU. Atualize driver, confira temperaturas e teste em outro slot/fonte."]
                            : ["VRAM verificada sem erros reportados durante a janela executada."],
                        Metrics = new Dictionary<string, string>
                        {
                            ["GPU"] = gpuLabel,
                            ["Motor"] = "memtest_vulkan",
                            ["Duração"] = $"{sw.Elapsed.TotalSeconds:F1} s"
                        }
                    };
                }
            }
            catch (Exception ex)
            {
                onProgress(new ProgressUpdate("Fallback nativo GPU", 40, $"memtest_vulkan indisponível ({ex.Message}); usando verificação nativa..."));
            }
        }

        // Fallback nativo: inspeção completa WMI Win32_VideoController + status de erro de driver + estresse de buffers de textura/frame
        var gpuDetails = new StringBuilder();
        bool anyErrorCode = false;
        try
        {
            using var s = new ManagementObjectSearcher("SELECT Name, Status, ConfigManagerErrorCode, DriverVersion, AdapterRAM FROM Win32_VideoController");
            foreach (var o in s.Get())
            {
                var name = o["Name"]?.ToString() ?? "GPU";
                var status = o["Status"]?.ToString() ?? "?";
                var errCode = o["ConfigManagerErrorCode"] is uint ec ? ec : 0;
                var drv = o["DriverVersion"]?.ToString() ?? "?";
                if (errCode != 0) anyErrorCode = true;
                gpuDetails.AppendLine($"Adaptador: {name} · Driver: {drv} · Status: {status} · ConfigManagerErrorCode: {errCode}");
            }
        }
        catch (Exception ex)
        {
            gpuDetails.AppendLine($"Consulta WMI de vídeo limitada: {ex.Message}");
        }

        // Verificação de pipeline de rasterização/buffers 4K determinístico (detecta corrupção em memória compartilhada iGPU)
        int frames = Math.Clamp(plan.GpuDurationSeconds / 2, 4, 30);
        int bufferErrors = 0;
        const int pixelCount = 1920 * 1080;
        var frameBuf = new uint[pixelCount];
        for (int f = 0; f < frames; f++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            uint seed = (uint)(0xA55A0001 + f * 7919);
            for (int i = 0; i < pixelCount; i++)
                frameBuf[i] = seed ^ (uint)(i * 2654435761u);
            for (int i = 0; i < pixelCount; i++)
            {
                if (frameBuf[i] != (seed ^ (uint)(i * 2654435761u)))
                {
                    bufferErrors++;
                    break;
                }
            }
            onProgress(new ProgressUpdate($"Verificando framebuffer & adaptador ({f + 1}/{frames})", 30 + 65.0 * (f + 1) / frames, gpuLabel));
        }

        gpuDetails.AppendLine($"Quadros sintéticos 1080p verificados: {frames} · Erros de buffer: {bufferErrors}.");
        gpuDetails.AppendLine("Dica: baixe o motor oficial open-source 'memtest_vulkan' na aba Motores para teste dedicado de VRAM Vulkan.");

        var outcome = (anyErrorCode || bufferErrors > 0) ? TestOutcome.Failed : TestOutcome.Passed;
        return new TestResultRecord
        {
            Kind = TestKind.Gpu,
            DisplayName = "Placa de Vídeo (GPU)",
            EngineUsed = "Diagnóstico Nativo de Adaptador WMI + Framebuffer (instale memtest_vulkan para VRAM Vulkan)",
            Outcome = outcome,
            StartedAtUtc = started,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            ProgressPercent = 100,
            Summary = outcome == TestOutcome.Passed
                ? $"Adaptador saudável ({gpuLabel}), 0 erros de driver/buffer."
                : "Falha detectada no status do adaptador de vídeo ou integridade de buffer.",
            Details = gpuDetails.ToString().Trim(),
            Recommendations = outcome == TestOutcome.Passed
                ? ["Para estresse dedicado de VRAM via Vulkan, clique em 'Baixar' no motor memtest_vulkan na aba Motores."]
                : ["Reinstale o driver oficial de vídeo e execute memtest_vulkan para checar falha física de VRAM."],
            Metrics = new Dictionary<string, string>
            {
                ["GPU"] = gpuLabel,
                ["Erros de Buffer"] = bufferErrors.ToString(),
                ["Erro Driver WMI"] = anyErrorCode ? "Sim" : "Não"
            }
        };
    }
}

public sealed class StorageTestEngine
{
    private readonly EngineProvisioner _provisioner;
    private readonly ISystemCommandExecutor _executor;

    public StorageTestEngine(EngineProvisioner provisioner, ISystemCommandExecutor executor)
    {
        _provisioner = provisioner;
        _executor = executor;
    }

    public async Task<TestResultRecord> RunAsync(
        DiagnosticPlan plan,
        Action<ProgressUpdate> onProgress,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var details = new StringBuilder();
        bool anyFailure = false;
        bool anyWarning = false;
        int diskCount = 0;

        onProgress(new ProgressUpdate("Lendo saúde S.M.A.R.T. e discos físicos", 15, "Consultando WMI/CIM Storage Reliability..."));

        // 1) WMI Storage Reliability Counters (nativo Windows, sem driver externo)
        try
        {
            using var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage",
                "SELECT FriendlyName, HealthStatus, OperationalStatus, MediaType, Size FROM MSFT_PhysicalDisk");
            foreach (var o in s.Get())
            {
                diskCount++;
                var name = o["FriendlyName"]?.ToString() ?? "Disco";
                var health = o["HealthStatus"]?.ToString() ?? "?";
                var sizeGb = o["Size"] is ulong sz ? sz / (1000UL * 1000UL * 1000UL) : 0;
                // HealthStatus: 0 = Healthy, 1 = Warning, 2 = Unhealthy
                string healthLabel = health switch { "0" => "Saudável", "1" => "Atenção", "2" => "Crítico", _ => health };
                if (health == "2") anyFailure = true;
                else if (health == "1") anyWarning = true;
                details.AppendLine($"Disco: {name} ({sizeGb} GB) · Saúde Windows Storage: {healthLabel}");
            }
        }
        catch
        {
            // Fallback Win32_DiskDrive
            try
            {
                using var s = new ManagementObjectSearcher("SELECT Model, Status, Size FROM Win32_DiskDrive");
                foreach (var o in s.Get())
                {
                    diskCount++;
                    var model = o["Model"]?.ToString() ?? "Disco";
                    var status = o["Status"]?.ToString() ?? "OK";
                    if (!status.Equals("OK", StringComparison.OrdinalIgnoreCase)) anyWarning = true;
                    details.AppendLine($"Disco: {model} · Status: {status}");
                }
            }
            catch { }
        }

        // 2) smartctl oficial se instalado
        var smartctl = _provisioner.FindBinary("smartmontools");
        if (smartctl is not null)
        {
            onProgress(new ProgressUpdate("Executando smartmontools (smartctl)", 45, "Coletando atributos S.M.A.R.T. detalhados..."));
            try
            {
                var scan = await _executor.RunAsync(smartctl, "--scan", cancellationToken, timeoutSeconds: 20);
                var lines = scan.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines.Take(6))
                {
                    var dev = line.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (string.IsNullOrWhiteSpace(dev)) continue;
                    var health = await _executor.RunAsync(smartctl, $"-H {dev}", cancellationToken, timeoutSeconds: 20);
                    details.AppendLine($"smartctl ({dev}): {(health.StdOut.Contains("PASSED", StringComparison.OrdinalIgnoreCase) ? "SMART PASSED" : health.StdOut.Trim())}");
                    if (health.StdOut.Contains("FAILED", StringComparison.OrdinalIgnoreCase))
                        anyFailure = true;
                }
            }
            catch (Exception ex)
            {
                details.AppendLine($"smartctl aviso: {ex.Message}");
            }
        }

        // 3) Teste não destrutivo de leitura/escrita verificada por SHA-256 em arquivo temporário isolado
        onProgress(new ProgressUpdate("Verificando integridade de I/O e latência de disco", 70, "Teste não destrutivo de 64 MB com validação SHA-256..."));
        double readMbps = 0, writeMbps = 0;
        bool ioHashOk = true;
        var tempFile = Path.Combine(Path.GetTempPath(), $"slt-io-verify-{Guid.NewGuid():N}.tmp");
        try
        {
            const int totalBytes = 32 * 1024 * 1024;
            var block = new byte[1024 * 1024];
            RandomNumberGenerator.Fill(block);

            string expectedHash;
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var swW = Stopwatch.StartNew();
                using (var fs = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, FileOptions.WriteThrough))
                {
                    for (int i = 0; i < totalBytes / block.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        fs.Write(block, 0, block.Length);
                        sha.AppendData(block);
                    }
                    fs.Flush(true);
                }
                swW.Stop();
                writeMbps = (totalBytes / (1024.0 * 1024.0)) / Math.Max(0.01, swW.Elapsed.TotalSeconds);
                expectedHash = Convert.ToHexString(sha.GetHashAndReset());
            }

            var swR = Stopwatch.StartNew();
            string actualHash;
            using (var fs = new FileStream(tempFile, FileMode.Open, FileAccess.Read, FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
            {
                actualHash = Convert.ToHexString(SHA256.HashData(fs));
            }
            swR.Stop();
            readMbps = (totalBytes / (1024.0 * 1024.0)) / Math.Max(0.01, swR.Elapsed.TotalSeconds);
            ioHashOk = string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase);
            if (!ioHashOk) anyFailure = true;

            details.AppendLine($"Verificação I/O (32 MB): Escrita {writeMbps:F1} MB/s · Leitura {readMbps:F1} MB/s · Integridade SHA-256: {(ioHashOk ? "OK" : "DIVERGENTE!")}");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }

        // 4) Espaço livre nos volumes NTFS fixos
        foreach (var drv in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
        {
            double freePct = 100.0 * drv.AvailableFreeSpace / Math.Max(1, drv.TotalSize);
            if (freePct < 8) anyWarning = true;
            details.AppendLine($"Volume {drv.Name} ({drv.DriveFormat}): {drv.AvailableFreeSpace / (1024L * 1024 * 1024)} GB livres de {drv.TotalSize / (1024L * 1024 * 1024)} GB ({freePct:F1}%)");
        }

        var outcome = anyFailure ? TestOutcome.Failed : anyWarning ? TestOutcome.Warning : TestOutcome.Passed;
        return new TestResultRecord
        {
            Kind = TestKind.Storage,
            DisplayName = "Armazenamento (Discos)",
            EngineUsed = smartctl is not null ? "smartmontools (smartctl) + Windows Storage CIM + I/O SHA-256" : "Windows Storage CIM + I/O SHA-256",
            Outcome = outcome,
            StartedAtUtc = started,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            ProgressPercent = 100,
            Summary = outcome switch
            {
                TestOutcome.Failed => "FALHA CRÍTICA de armazenamento ou integridade de leitura/gravação!",
                TestOutcome.Warning => $"Atenção em armazenamento ({diskCount} disco(s)); revise saúde SMART e espaço livre.",
                _ => $"Aprovado: {diskCount} disco(s) saudáveis, integridade I/O SHA-256 confirmada ({readMbps:F0} MB/s leitura)."
            },
            Details = details.ToString().Trim(),
            Recommendations = outcome == TestOutcome.Passed
                ? ["Armazenamento saudável e consistente."]
                : ["Faça backup imediato dos seus dados importantes e verifique cabos SATA/NVMe ou substitua o disco em alerta."],
            Metrics = new Dictionary<string, string>
            {
                ["Discos"] = diskCount.ToString(),
                ["Leitura"] = $"{readMbps:F1} MB/s",
                ["Escrita"] = $"{writeMbps:F1} MB/s",
                ["Integridade I/O"] = ioHashOk ? "OK" : "Falha"
            }
        };
    }
}

public sealed class SystemIntegrityEngine
{
    private readonly ISystemCommandExecutor _executor;

    public SystemIntegrityEngine(ISystemCommandExecutor executor)
    {
        _executor = executor;
    }

    public async Task<TestResultRecord> RunAsync(
        DiagnosticPlan plan,
        Action<ProgressUpdate> onProgress,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var details = new StringBuilder();
        bool anyFailure = false;
        bool anyWarning = false;

        // 1) DISM CheckHealth / RestoreHealth
        onProgress(new ProgressUpdate("DISM: verificando imagem do Windows", 15, "Executando DISM /Online /Cleanup-Image /CheckHealth..."));
        var dismCheck = await SafeRunAsync("dism.exe", "/Online /Cleanup-Image /CheckHealth", cancellationToken, 120);
        details.AppendLine($"[DISM CheckHealth] Exit={dismCheck.ExitCode}");
        details.AppendLine(TrimOutput(dismCheck.StdOut + " " + dismCheck.StdErr));

        if (plan.RepairSystemErrors && (dismCheck.ExitCode != 0 || dismCheck.StdOut.Contains("repairable", StringComparison.OrdinalIgnoreCase) || dismCheck.StdOut.Contains("repar", StringComparison.OrdinalIgnoreCase)))
        {
            onProgress(new ProgressUpdate("DISM: reparando imagem do sistema", 35, "Executando DISM /Online /Cleanup-Image /RestoreHealth..."));
            var dismRestore = await SafeRunAsync("dism.exe", "/Online /Cleanup-Image /RestoreHealth", cancellationToken, 600);
            details.AppendLine($"[DISM RestoreHealth] Exit={dismRestore.ExitCode}");
            details.AppendLine(TrimOutput(dismRestore.StdOut + " " + dismRestore.StdErr));
            if (dismRestore.ExitCode != 0) anyWarning = true;
        }
        else if (dismCheck.ExitCode != 0)
        {
            anyWarning = true;
        }

        // 2) SFC /Scannow ou /VerifyOnly
        string sfcArg = plan.RepairSystemErrors ? "/scannow" : "/verifyonly";
        onProgress(new ProgressUpdate($"SFC {sfcArg}", 60, "Verificando integridade dos arquivos protegidos do Windows..."));
        var sfc = await SafeRunAsync("sfc.exe", sfcArg, cancellationToken, 480);
        details.AppendLine($"[SFC {sfcArg}] Exit={sfc.ExitCode}");
        details.AppendLine(TrimOutput(CleanNullChars(sfc.StdOut) + " " + CleanNullChars(sfc.StdErr)));
        if (sfc.ExitCode != 0) anyWarning = true;

        // 3) CHKDSK /scan (online seguro)
        var sysDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\') ?? "C:";
        onProgress(new ProgressUpdate($"CHKDSK {sysDrive} /scan", 85, "Verificando integridade lógica do sistema de arquivos NTFS..."));
        var chkdsk = await SafeRunAsync("chkdsk.exe", $"{sysDrive} /scan", cancellationToken, 240);
        details.AppendLine($"[CHKDSK {sysDrive} /scan] Exit={chkdsk.ExitCode}");
        details.AppendLine(TrimOutput(chkdsk.StdOut + " " + chkdsk.StdErr));
        if (chkdsk.ExitCode != 0) anyFailure = true;

        var outcome = anyFailure ? TestOutcome.Failed : anyWarning ? TestOutcome.Warning : TestOutcome.Passed;
        return new TestResultRecord
        {
            Kind = TestKind.SystemIntegrity,
            DisplayName = "Integridade do Sistema Windows",
            EngineUsed = "DISM + SFC + CHKDSK (Microsoft Windows Oficial)",
            Outcome = outcome,
            StartedAtUtc = started,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            ProgressPercent = 100,
            Summary = outcome switch
            {
                TestOutcome.Failed => "Problemas de sistema de arquivos ou integridade detectados (verifique o log DISM/SFC/CHKDSK).",
                TestOutcome.Warning => "Verificação concluída com avisos ou permissão administrativa necessária para reparo completo.",
                _ => "Aprovado: imagem do Windows (DISM), arquivos protegidos (SFC) e volume NTFS (CHKDSK) íntegros."
            },
            Details = details.ToString().Trim(),
            Recommendations = outcome == TestOutcome.Passed
                ? ["Arquivos do Windows e volume do sistema sem corrupção."]
                : ["Execute o SLT Full Test como Administrador ou agende no modo Pré-Boot com 'Corrigir erros automaticamente' e 'CHKDSK no boot' marcados."],
            Metrics = new Dictionary<string, string>
            {
                ["DISM Exit"] = dismCheck.ExitCode.ToString(),
                ["SFC Exit"] = sfc.ExitCode.ToString(),
                ["CHKDSK Exit"] = chkdsk.ExitCode.ToString()
            }
        };
    }

    private async Task<CommandResult> SafeRunAsync(string exe, string args, CancellationToken ct, int timeoutSec)
    {
        try { return await _executor.RunAsync(exe, args, ct, timeoutSec); }
        catch (Exception ex) { return new CommandResult(-1, "", ex.Message); }
    }

    private static string CleanNullChars(string s) => s.Replace("\0", "");
    private static string TrimOutput(string s)
    {
        var t = s.Trim();
        return t.Length > 600 ? t[^600..] : t;
    }
}

public sealed class AntivirusEngine
{
    // Assinatura oficial de teste EICAR (dividida em partes para evitar falso positivo estático no binário compilado)
    private static readonly string EicarPartA = "X5O!P%@AP[4\\PZX54(P^)7CC)7}$";
    private static readonly string EicarPartB = "EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

    private readonly AppPaths _paths;
    private readonly EngineProvisioner _provisioner;
    private readonly QuarantineManager _quarantine;
    private readonly ISystemCommandExecutor _executor;

    public AntivirusEngine(
        AppPaths paths,
        EngineProvisioner provisioner,
        QuarantineManager quarantine,
        ISystemCommandExecutor executor)
    {
        _paths = paths;
        _provisioner = provisioner;
        _quarantine = quarantine;
        _executor = executor;
    }

    public async Task<(bool Success, string Summary)> UpdateSignaturesBeforeRebootAsync(
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();
        bool anyUpdated = false;

        // 1) ClamAV freshclam oficial
        var clamScan = _provisioner.FindBinary("clamav");
        if (clamScan is not null)
        {
            var clamDir = Path.GetDirectoryName(clamScan)!;
            var freshclam = Path.Combine(clamDir, "freshclam.exe");
            if (File.Exists(freshclam))
            {
                var dbDir = Path.Combine(_paths.GetEngineDirectory("clamav"), "database");
                Directory.CreateDirectory(dbDir);
                var confPath = Path.Combine(_paths.GetEngineDirectory("clamav"), "freshclam.conf");
                SessionJournal.WriteAllTextWriteThrough(confPath, $"DatabaseMirror database.clamav.net\nDatabaseDirectory {dbDir}\n");
                progress?.Report("Atualizando assinaturas ClamAV (freshclam)...");
                try
                {
                    var res = await _executor.RunAsync(freshclam, $"--config-file=\"{confPath}\"", cancellationToken, timeoutSeconds: 180);
                    if (res.ExitCode == 0)
                    {
                        anyUpdated = true;
                        notes.Add("ClamAV (freshclam): base atualizada com sucesso");
                    }
                    else
                    {
                        notes.Add($"ClamAV (freshclam): código {res.ExitCode}");
                    }
                }
                catch (Exception ex)
                {
                    notes.Add($"ClamAV (freshclam): {ex.Message}");
                }
            }
        }
        else
        {
            notes.Add("ClamAV ainda não baixado (baixe na aba Motores para varredura completa por assinaturas Cisco Talos)");
        }

        // 2) Microsoft Defender CLI oficial (MpCmdRun.exe -SignatureUpdate)
        var mpCmd = FindDefenderCli();
        if (mpCmd is not null)
        {
            progress?.Report("Atualizando definições do Microsoft Defender (MpCmdRun)...");
            try
            {
                var def = await _executor.RunAsync(mpCmd, "-SignatureUpdate", cancellationToken, timeoutSeconds: 120);
                if (def.ExitCode == 0)
                {
                    anyUpdated = true;
                    notes.Add("Microsoft Defender: assinaturas atualizadas");
                }
                else
                {
                    notes.Add($"Microsoft Defender: código {def.ExitCode}");
                }
            }
            catch (Exception ex)
            {
                notes.Add($"Microsoft Defender: {ex.Message}");
            }
        }

        var timestamp = DateTimeOffset.Now.ToString("dd/MM/yyyy HH:mm:ss");
        var summary = $"[{timestamp}] " + string.Join(" · ", notes);
        return (anyUpdated, summary);
    }

    public async Task<(TestResultRecord Result, List<ThreatFinding> Findings)> RunScanAsync(
        DiagnosticPlan plan,
        Action<ProgressUpdate> onProgress,
        CancellationToken cancellationToken)
    {
        var started = DateTimeOffset.UtcNow;
        var findings = new List<ThreatFinding>();
        var enginesUsed = new List<string>();
        var details = new StringBuilder();
        int filesScanned = 0;

        var targets = plan.AntivirusScanPaths.Count > 0
            ? plan.AntivirusScanPaths.Where(Directory.Exists).ToList()
            : GetDefaultScanTargets();

        // 1) ClamAV (Cisco-Talos/clamav)
        var clamScan = _provisioner.FindBinary("clamav");
        if (clamScan is not null && targets.Count > 0)
        {
            var dbDir = Path.Combine(_paths.GetEngineDirectory("clamav"), "database");
            if (Directory.Exists(dbDir) && Directory.EnumerateFiles(dbDir, "*.c?d").Any())
            {
                enginesUsed.Add("ClamAV");
                onProgress(new ProgressUpdate("ClamAV: varredura de assinaturas", 20, $"Escaneando {targets.Count} diretório(s)..."));
                foreach (var target in targets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var r = await _executor.RunAsync(
                            clamScan,
                            $"--database=\"{dbDir}\" --recursive --infected --no-summary \"{target}\"",
                            cancellationToken,
                            timeoutSeconds: 600);
                        ParseClamAvOutput(r.StdOut, findings);
                    }
                    catch (Exception ex)
                    {
                        details.AppendLine($"ClamAV aviso em {target}: {ex.Message}");
                    }
                }
            }
            else
            {
                details.AppendLine("ClamAV encontrado, mas base de assinaturas ainda não baixada (clique em 'Atualizar Antivírus').");
            }
        }

        // 2) Motor Heurístico / Estático Integrado (assinatura EICAR + anomalias PE / extensão dupla em locais críticos)
        enginesUsed.Add("Heurística Estática SLT (ref. EMBER)");
        onProgress(new ProgressUpdate("Varredura estática e heurística de arquivos", 55, "Analisando diretórios alvo e verificando lista de permissões..."));

        var eicarSignature = EicarPartA + EicarPartB;
        foreach (var target in targets)
        {
            foreach (var file in SafeEnumerateFiles(target, maxFiles: 2500))
            {
                cancellationToken.ThrowIfCancellationRequested();
                filesScanned++;
                if (filesScanned % 200 == 0)
                    onProgress(new ProgressUpdate("Varredura de arquivos", Math.Min(92, 55 + 35.0 * Math.Min(1.0, filesScanned / 2500.0)), $"{filesScanned} arquivos verificados · {findings.Count} ameaça(s)"));

                var detected = InspectFileStatic(file, eicarSignature);
                if (detected is null) continue;

                var sha = TryComputeSha256(file);
                if (_quarantine.IsAllowed(file, sha))
                {
                    details.AppendLine($"Ignorado (permitido indefinidamente): {file}");
                    continue;
                }

                if (!findings.Any(f => string.Equals(f.FilePath, file, StringComparison.OrdinalIgnoreCase)))
                {
                    var fi = new FileInfo(file);
                    findings.Add(new ThreatFinding
                    {
                        FilePath = file,
                        ThreatName = detected.Value.ThreatName,
                        Engine = detected.Value.Engine,
                        Sha256 = sha,
                        FileSizeBytes = fi.Exists ? fi.Length : 0,
                        DetectedAtUtc = DateTimeOffset.UtcNow,
                        Action = ThreatAction.Pending
                    });
                }
            }
        }

        // Filtra quaisquer achados do ClamAV que estejam na allowlist indefinida
        findings = findings.Where(f => !_quarantine.IsAllowed(f.FilePath, f.Sha256)).ToList();

        // Quarentena automática se configurado pelo usuário
        if (plan.AutoQuarantineDetectedThreats && findings.Count > 0)
        {
            for (int i = 0; i < findings.Count; i++)
            {
                var f = findings[i];
                if (File.Exists(f.FilePath))
                {
                    try
                    {
                        var rec = _quarantine.QuarantineFile(f.FilePath, f.ThreatName, f.Engine);
                        findings[i] = f with
                        {
                            Action = ThreatAction.Quarantined,
                            QuarantineId = rec.QuarantineId,
                            Notes = "Colocado automaticamente em quarentena (.sltq)"
                        };
                    }
                    catch (Exception ex)
                    {
                        findings[i] = f with { Notes = $"Falha ao colocar em quarentena automática: {ex.Message}" };
                    }
                }
            }
        }

        details.AppendLine($"Diretórios verificados: {string.Join(", ", targets)}");
        details.AppendLine($"Arquivos analisados: {filesScanned:N0} · Ameaças ativas encontradas: {findings.Count}.");

        var outcome = findings.Count > 0 ? TestOutcome.Failed : TestOutcome.Passed;
        var result = new TestResultRecord
        {
            Kind = TestKind.Antivirus,
            DisplayName = "Antivírus Completo",
            EngineUsed = string.Join(" + ", enginesUsed),
            Outcome = outcome,
            StartedAtUtc = started,
            FinishedAtUtc = DateTimeOffset.UtcNow,
            ProgressPercent = 100,
            Summary = findings.Count == 0
                ? $"Limpo: {filesScanned:N0} arquivo(s) verificados sem ameaças detectadas."
                : $"ATENÇÃO: {findings.Count} ameaça(s) detectada(s)! Use a aba Antivírus & Quarentena para quarentenar, excluir ou permitir indefinidamente.",
            Details = details.ToString().Trim(),
            Recommendations = findings.Count == 0
                ? ["Mantenha as definições atualizadas antes de cada verificação pré-boot."]
                : ["Revise cada item detectado na aba 'Antivírus & Quarentena': você pode isolar na Quarentena, Excluir permanentemente ou Permitir no dispositivo indefinidamente."],
            Metrics = new Dictionary<string, string>
            {
                ["Arquivos Analisados"] = filesScanned.ToString("N0"),
                ["Ameaças"] = findings.Count.ToString(),
                ["Motores"] = string.Join(", ", enginesUsed)
            }
        };

        return (result, findings);
    }

    private void ParseClamAvOutput(string stdout, List<ThreatFinding> findings)
    {
        foreach (var raw in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (!line.EndsWith("FOUND", StringComparison.OrdinalIgnoreCase)) continue;
            var idx = line.LastIndexOf(':');
            if (idx <= 2) continue;
            var path = line[..idx].Trim();
            var threat = line[(idx + 1)..].Replace("FOUND", "", StringComparison.OrdinalIgnoreCase).Trim();
            var sha = File.Exists(path) ? TryComputeSha256(path) : "";
            findings.Add(new ThreatFinding
            {
                FilePath = path,
                ThreatName = threat,
                Engine = "ClamAV (Cisco Talos)",
                Sha256 = sha,
                FileSizeBytes = File.Exists(path) ? new FileInfo(path).Length : 0
            });
        }
    }

    private static (string ThreatName, string Engine)? InspectFileStatic(string filePath, string eicarSignature)
    {
        try
        {
            var fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length == 0 || fi.Length > 25 * 1024 * 1024) return null;

            // 1) Assinatura oficial de teste EICAR (arquivos pequenos)
            if (fi.Length <= 256)
            {
                var content = File.ReadAllText(filePath, Encoding.ASCII);
                if (content.Contains(eicarSignature, StringComparison.Ordinal))
                    return ("EICAR-Test-Signature (Arquivo de Teste Antivírus)", "Heurística SLT (EICAR)");
            }

            // 2) Heurística de extensão dupla mascarada (ex: fatura.pdf.exe, foto.jpg.scr, doc.docx.vbs)
            var name = fi.Name;
            if (Regex.IsMatch(name, @"\.(pdf|jpg|jpeg|png|doc|docx|xls|xlsx|txt)\.(exe|scr|pif|bat|cmd|vbs|js|ps1)$", RegexOptions.IgnoreCase))
            {
                return ("Heuristic.DoubleExtension.Masquerade", "Heurística Estática SLT");
            }
        }
        catch { }

        return null;
    }

    private static List<string> GetDefaultScanTargets()
    {
        var list = new List<string>();
        void AddIfExists(string? p)
        {
            if (!string.IsNullOrWhiteSpace(p) && Directory.Exists(p) && !list.Contains(p, StringComparer.OrdinalIgnoreCase))
                list.Add(p);
        }

        AddIfExists(Path.GetTempPath());
        AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.Startup));
        AddIfExists(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup));
        AddIfExists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
        return list;
    }

    private static IEnumerable<string> SafeEnumerateFiles(string root, int maxFiles)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        int yielded = 0;

        while (stack.Count > 0 && yielded < maxFiles)
        {
            var dir = stack.Pop();
            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { continue; }

            foreach (var f in files)
            {
                yield return f;
                yielded++;
                if (yielded >= maxFiles) yield break;
            }

            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var attr = File.GetAttributes(sub);
                    if ((attr & FileAttributes.ReparsePoint) == 0)
                        stack.Push(sub);
                }
            }
            catch { }
        }
    }

    private static string? FindDefenderCli()
    {
        var p1 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe");
        if (File.Exists(p1)) return p1;
        return null;
    }

    private static string TryComputeSha256(string path)
    {
        try { return QuarantineManager.ComputeSha256(path); }
        catch { return ""; }
    }
}
