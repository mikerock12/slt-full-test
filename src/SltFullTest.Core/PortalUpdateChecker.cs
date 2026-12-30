using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;

namespace SltFullTest.Core;

public sealed record PortalUpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    string DownloadUrl,
    string? Sha256,
    string SourceName,
    bool UpdateAvailable);

public static class SemanticVersionComparer
{
    public static int Compare(string a, string b)
    {
        var pa = ParseParts(a);
        var pb = ParseParts(b);
        var max = Math.Max(pa.Length, pb.Length);
        for (var i = 0; i < max; i++)
        {
            var va = i < pa.Length ? pa[i] : 0;
            var vb = i < pb.Length ? pb[i] : 0;
            var cmp = va.CompareTo(vb);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    private static int[] ParseParts(string raw)
    {
        var clean = raw.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        var tokens = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var list = new List<int>();
        foreach (var token in tokens)
            list.Add(int.TryParse(token, out var n) ? n : 0);
        return list.Count == 0 ? [0, 0, 0] : list.ToArray();
    }
}

public sealed class PortalUpdateChecker
{
    public const string PortalAppUrl = "https://softwares.smellsliketech.com.br/apps/slt-full-test/";
    public const string PortalReleaseApiUrl = "https://softwares.smellsliketech.com.br/api/releases/slt-full-test";
    public const string GitHubRepoUrl = "https://github.com/mikerock12/slt-full-test";
    public const string GitHubLatestReleaseApiUrl = "https://api.github.com/repos/mikerock12/slt-full-test/releases/latest";

    private readonly HttpClient _http;

    public PortalUpdateChecker(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public static string CurrentVersion
    {
        get
        {
            var info = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            return info?.Split('+')[0] ?? "1.0.0";
        }
    }

    public async Task<PortalUpdateInfo> CheckAsync(string? currentVersionOverride = null, CancellationToken cancellationToken = default)
    {
        var current = string.IsNullOrWhiteSpace(currentVersionOverride) ? CurrentVersion : currentVersionOverride;

        // 1) Consulta primária no portal oficial Smells Like Tech
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, PortalReleaseApiUrl);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("SLT-Full-Test", current));
            using var resp = await _http.SendAsync(req, cancellationToken);
            if (resp.IsSuccessStatusCode)
            {
                await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
                var root = doc.RootElement;
                var latest = (root.TryGetProperty("version", out var vProp) ? vProp.GetString() : null)?.TrimStart('v', 'V');
                if (!string.IsNullOrWhiteSpace(latest))
                {
                    var sha = root.TryGetProperty("sha256", out var sProp) ? sProp.GetString() : null;
                    var url = root.TryGetProperty("url", out var uProp) && !string.IsNullOrWhiteSpace(uProp.GetString())
                        ? uProp.GetString()!
                        : PortalAppUrl;
                    return new PortalUpdateInfo(
                        current,
                        latest,
                        url,
                        sha,
                        "Portal Smells Like Tech",
                        SemanticVersionComparer.Compare(latest, current) > 0);
                }
            }
        }
        catch
        {
            // Fallback para API pública do GitHub caso o portal esteja indisponível
        }

        using var ghReq = new HttpRequestMessage(HttpMethod.Get, GitHubLatestReleaseApiUrl);
        ghReq.Headers.UserAgent.Add(new ProductInfoHeaderValue("SLT-Full-Test", current));
        ghReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var ghResp = await _http.SendAsync(ghReq, cancellationToken);
        ghResp.EnsureSuccessStatusCode();
        await using var ghStream = await ghResp.Content.ReadAsStreamAsync(cancellationToken);
        using var ghDoc = await JsonDocument.ParseAsync(ghStream, cancellationToken: cancellationToken);
        var ghRoot = ghDoc.RootElement;
        var ghVersion = (ghRoot.GetProperty("tag_name").GetString() ?? current).TrimStart('v', 'V');
        var ghUrl = ghRoot.TryGetProperty("html_url", out var htmlProp) && !string.IsNullOrWhiteSpace(htmlProp.GetString())
            ? htmlProp.GetString()!
            : GitHubRepoUrl + "/releases/latest";

        return new PortalUpdateInfo(
            current,
            ghVersion,
            ghUrl,
            null,
            "GitHub Releases",
            SemanticVersionComparer.Compare(ghVersion, current) > 0);
    }
}
