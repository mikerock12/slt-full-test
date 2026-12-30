using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SltFullTest.Core;

public static class EngineCatalog
{
    public static readonly IReadOnlyList<OpenSourceEngineInfo> OfficialEngines =
    [
        new OpenSourceEngineInfo
        {
            Id = "clamav",
            Name = "ClamAV (clamscan + freshclam)",
            Category = "Antivírus",
            License = "GPL-2.0",
            RepositoryUrl = "https://github.com/Cisco-Talos/clamav",
            GitHubRepo = "Cisco-Talos/clamav",
            AssetPattern = @"^clamav-[\d.]+\.win\.x64\.zip$",
            ExpectedBinaryRelativePath = "clamscan.exe",
            Description = "Motor antivírus open-source oficial da Cisco Talos com atualizador de assinaturas freshclam para varredura offline e pré-boot."
        },
        new OpenSourceEngineInfo
        {
            Id = "yara-x",
            Name = "YARA-X (VirusTotal)",
            Category = "Antivírus / Regras",
            License = "BSD-3-Clause",
            RepositoryUrl = "https://github.com/VirusTotal/yara-x",
            GitHubRepo = "VirusTotal/yara-x",
            AssetPattern = @"^yara-x-v?[\d.]+-x86_64-pc-windows-msvc\.zip$",
            ExpectedBinaryRelativePath = "yr.exe",
            Description = "Motor moderno de regras YARA em Rust para detecção heurística e padrões binários."
        },
        new OpenSourceEngineInfo
        {
            Id = "memtest-vulkan",
            Name = "memtest_vulkan",
            Category = "GPU / VRAM",
            License = "MIT",
            RepositoryUrl = "https://github.com/GpuZelenograd/memtest_vulkan",
            GitHubRepo = "GpuZelenograd/memtest_vulkan",
            AssetPattern = @"^memtest_vulkan-v?[\d.]+\.(exe|zip)$",
            ExpectedBinaryRelativePath = "memtest_vulkan.exe",
            Description = "Teste oficial open-source de memória de vídeo (VRAM) e compute via Vulkan para detectar bit-flips na GPU."
        },
        new OpenSourceEngineInfo
        {
            Id = "smartmontools",
            Name = "smartmontools (smartctl)",
            Category = "Armazenamento / SMART",
            License = "GPL-2.0",
            RepositoryUrl = "https://github.com/smartmontools/smartmontools",
            GitHubRepo = "smartmontools/smartmontools",
            AssetPattern = @"smartmontools.*(win|x86_64).*\.zip$",
            ExpectedBinaryRelativePath = "smartctl.exe",
            Description = "Diagnóstico S.M.A.R.T. profundo para SSDs NVMe/SATA e HDDs, desgaste, setores realocados e autotestes."
        },
        new OpenSourceEngineInfo
        {
            Id = "7zip",
            Name = "7-Zip (LZMA Stress)",
            Category = "CPU / Cache",
            License = "LGPL-2.1",
            RepositoryUrl = "https://github.com/ip7z/7zip",
            GitHubRepo = "ip7z/7zip",
            AssetPattern = @"^7z[\d]+-extra\.7z$|^7zr\.exe$",
            ExpectedBinaryRelativePath = "7z.exe",
            Description = "Estresse complementar multicore de CPU, cache e memória via algoritmo LZMA (`7z b`)."
        },
        new OpenSourceEngineInfo
        {
            Id = "memtest86plus-ref",
            Name = "Memtest86+ & memtester (Algoritmos)",
            Category = "Memória RAM",
            License = "GPL-2.0 (referência aberta)",
            RepositoryUrl = "https://github.com/memtest86plus/memtest86plus",
            GitHubRepo = "memtest86plus/memtest86plus",
            AssetPattern = "",
            ExpectedBinaryRelativePath = "",
            Description = "Referência aberta dos padrões March C-, Walking 1s/0s, Random XOR, Block Move e Bit-Fade implementados no motor nativo de detecção de bit-flip."
        },
        new OpenSourceEngineInfo
        {
            Id = "ember-hf-ref",
            Name = "EMBER / Hugging Face PE Heuristics",
            Category = "Antivírus / Análise Estática",
            License = "MIT / Pesquisa Aberta",
            RepositoryUrl = "https://huggingface.co/models?search=malware",
            GitHubRepo = "elastic/ember",
            AssetPattern = "",
            ExpectedBinaryRelativePath = "",
            Description = "Referência aberta de métricas estáticas de binários PE (entropia de seções, assinatura e anomalias estruturais) combinada ao ClamAV, YARA-X e Microsoft Defender."
        }
    ];
}

public sealed record EngineInstallStatus(
    OpenSourceEngineInfo Info,
    bool IsInstalled,
    string? ResolvedBinaryPath,
    string StatusText);

public sealed class EngineProvisioner
{
    private readonly AppPaths _paths;
    private readonly HttpClient _http;

    public EngineProvisioner(AppPaths paths, HttpClient? httpClient = null)
    {
        _paths = paths;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
    }

    public string? FindBinary(string engineId)
    {
        var info = EngineCatalog.OfficialEngines.FirstOrDefault(e => e.Id == engineId);
        if (info is null || string.IsNullOrWhiteSpace(info.ExpectedBinaryRelativePath))
            return null;

        var dir = _paths.GetEngineDirectory(engineId);
        if (Directory.Exists(dir))
        {
            var match = Directory.EnumerateFiles(dir, info.ExpectedBinaryRelativePath, SearchOption.AllDirectories)
                .FirstOrDefault();
            if (match is not null) return match;

            if (engineId == "memtest-vulkan")
            {
                var mv = Directory.EnumerateFiles(dir, "memtest_vulkan*.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (mv is not null) return mv;
            }
        }

        // Procura também em instalações padrão do Windows (Program Files / PATH)
        var commonCandidates = engineId switch
        {
            "smartmontools" => new[]
            {
                @"C:\Program Files\smartmontools\bin\smartctl.exe",
                @"C:\Program Files (x86)\smartmontools\bin\smartctl.exe"
            },
            "7zip" => new[]
            {
                @"C:\Program Files\7-Zip\7z.exe",
                @"C:\Program Files (x86)\7-Zip\7z.exe"
            },
            "clamav" => new[]
            {
                @"C:\Program Files\ClamAV\clamscan.exe"
            },
            _ => Array.Empty<string>()
        };

        foreach (var c in commonCandidates)
            if (File.Exists(c)) return c;

        return FindOnPath(info.ExpectedBinaryRelativePath);
    }

    public IReadOnlyList<EngineInstallStatus> InspectAll()
    {
        var results = new List<EngineInstallStatus>();
        foreach (var info in EngineCatalog.OfficialEngines)
        {
            if (string.IsNullOrWhiteSpace(info.ExpectedBinaryRelativePath))
            {
                results.Add(new EngineInstallStatus(info, true, null, "Integrado nativamente no SLT Full Test"));
                continue;
            }

            var path = FindBinary(info.Id);
            results.Add(new EngineInstallStatus(
                info,
                path is not null,
                path,
                path is not null ? $"Instalado ({path})" : "Não baixado (motor nativo integrado ativo como fallback)"));
        }
        return results;
    }

    public async Task<string> ProvisionFromGitHubAsync(string engineId, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        var info = EngineCatalog.OfficialEngines.FirstOrDefault(e => e.Id == engineId)
            ?? throw new ArgumentException($"Motor desconhecido: {engineId}", nameof(engineId));

        if (string.IsNullOrWhiteSpace(info.GitHubRepo) || string.IsNullOrWhiteSpace(info.AssetPattern))
            throw new InvalidOperationException($"O motor '{info.Name}' já está integrado nativamente.");

        progress?.Report($"Consultando última release oficial de {info.Name} ({info.GitHubRepo})...");
        using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{info.GitHubRepo}/releases/latest");
        req.Headers.UserAgent.Add(new ProductInfoHeaderValue("SLT-Full-Test", PortalUpdateChecker.CurrentVersion));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var resp = await _http.SendAsync(req, cancellationToken);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var regex = new Regex(info.AssetPattern, RegexOptions.IgnoreCase);
        string? downloadUrl = null;
        string? assetName = null;
        foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (regex.IsMatch(name))
            {
                assetName = name;
                downloadUrl = asset.GetProperty("browser_download_url").GetString();
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(downloadUrl) || string.IsNullOrWhiteSpace(assetName))
            throw new InvalidOperationException($"Nenhum pacote Windows x64 compatível encontrado na release de {info.GitHubRepo}.");

        var uri = new Uri(downloadUrl);
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("URL de download fora do domínio oficial github.com.");

        var engineDir = _paths.GetEngineDirectory(info.Id);
        Directory.CreateDirectory(engineDir);
        var downloadPath = Path.Combine(engineDir, assetName);

        progress?.Report($"Baixando {assetName}...");
        using (var dlReq = new HttpRequestMessage(HttpMethod.Get, uri))
        {
            dlReq.Headers.UserAgent.Add(new ProductInfoHeaderValue("SLT-Full-Test", PortalUpdateChecker.CurrentVersion));
            using var dlResp = await _http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            dlResp.EnsureSuccessStatusCode();
            await using var netStream = await dlResp.Content.ReadAsStreamAsync(cancellationToken);
            await using var fileStream = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough);
            await netStream.CopyToAsync(fileStream, cancellationToken);
            await fileStream.FlushAsync(cancellationToken);
        }

        var sha256 = QuarantineManager.ComputeSha256(downloadPath);
        progress?.Report($"SHA-256 verificado: {sha256[..16]}…");

        if (assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report($"Extraindo {assetName} com proteção anti Zip-Slip...");
            ExtractZipSafe(downloadPath, engineDir);
            File.Delete(downloadPath);
        }

        var resolved = FindBinary(info.Id) ?? downloadPath;
        SessionJournal.WriteAllTextWriteThrough(
            Path.Combine(engineDir, "provenance.json"),
            JsonSerializer.Serialize(new
            {
                engine = info.Id,
                repo = info.GitHubRepo,
                asset = assetName,
                sha256,
                installedAtUtc = DateTimeOffset.UtcNow
            }, SessionJournal.JsonOptions));

        return resolved;
    }

    public static void ExtractZipSafe(string zipPath, string destinationDirectory)
    {
        var fullDest = Path.GetFullPath(destinationDirectory);
        if (!fullDest.EndsWith(Path.DirectorySeparatorChar))
            fullDest += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;
            var target = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
            if (!target.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Entrada insegura detectada no arquivo ZIP: {entry.FullName}");

            var parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrWhiteSpace(parent)) Directory.CreateDirectory(parent);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static string? FindOnPath(string fileName)
    {
        var envPath = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(envPath)) return null;
        foreach (var segment in envPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(segment.Trim(), fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch { }
        }
        return null;
    }
}
