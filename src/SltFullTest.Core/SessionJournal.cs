using System.Text;
using System.Text.Json;

namespace SltFullTest.Core;

/// <summary>
/// Persistência resistente a quedas/BSOD: todas as gravações usam FileOptions.WriteThrough
/// (FlushFileBuffers) e substituição atômica para o estado da sessão.
/// </summary>
public sealed class SessionJournal
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions LineJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly AppPaths _paths;
    private readonly object _gate = new();

    public SessionJournal(AppPaths paths)
    {
        _paths = paths;
        _paths.EnsureDirectories();
    }

    public void SaveStateAtomic(SessionState state)
    {
        lock (_gate)
        {
            var dir = _paths.GetSessionDirectory(state.SessionId);
            Directory.CreateDirectory(dir);
            var targetPath = _paths.GetSessionStateFile(state.SessionId);
            var tempPath = targetPath + ".tmp";
            var json = JsonSerializer.Serialize(state, JsonOptions);
            WriteAllTextWriteThrough(tempPath, json);
            File.Move(tempPath, targetPath, overwrite: true);
            WriteAllTextWriteThrough(_paths.LatestSessionPointerFile, state.SessionId);
        }
    }

    public void AppendLog(string sessionId, string level, string category, string message, TestKind? test = null, double? progress = null)
    {
        lock (_gate)
        {
            var dir = _paths.GetSessionDirectory(sessionId);
            Directory.CreateDirectory(dir);
            var journalPath = _paths.GetSessionJournalFile(sessionId);
            var entry = new JournalEntry
            {
                TimestampUtc = DateTimeOffset.UtcNow,
                Level = level,
                Category = category,
                Message = message,
                Test = test,
                ProgressPercent = progress
            };
            var line = JsonSerializer.Serialize(entry, LineJsonOptions) + Environment.NewLine;
            var bytes = Encoding.UTF8.GetBytes(line);
            using var fs = new FileStream(
                journalPath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite,
                4096,
                FileOptions.WriteThrough);
            fs.Write(bytes, 0, bytes.Length);
            fs.Flush(flushToDisk: true);
        }
    }

    public SessionState? LoadState(string sessionId)
    {
        var path = _paths.GetSessionStateFile(sessionId);
        if (!File.Exists(path)) return null;
        try
        {
            var json = File.ReadAllText(path, Encoding.UTF8);
            return JsonSerializer.Deserialize<SessionState>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public SessionState? LoadLatestSession()
    {
        if (File.Exists(_paths.LatestSessionPointerFile))
        {
            var id = File.ReadAllText(_paths.LatestSessionPointerFile, Encoding.UTF8).Trim();
            if (!string.IsNullOrWhiteSpace(id))
            {
                var latest = LoadState(id);
                if (latest is not null) return latest;
            }
        }

        return ListSessions().FirstOrDefault();
    }

    public IReadOnlyList<SessionState> ListSessions()
    {
        if (!Directory.Exists(_paths.SessionsDirectory))
            return Array.Empty<SessionState>();

        var result = new List<SessionState>();
        foreach (var dir in Directory.GetDirectories(_paths.SessionsDirectory))
        {
            var stateFile = Path.Combine(dir, "session-state.json");
            if (!File.Exists(stateFile)) continue;
            try
            {
                var state = JsonSerializer.Deserialize<SessionState>(File.ReadAllText(stateFile, Encoding.UTF8), JsonOptions);
                if (state is not null) result.Add(state);
            }
            catch
            {
                // Ignora arquivo corrompido isolado
            }
        }

        return result.OrderByDescending(s => s.CreatedAtUtc).ToList();
    }

    public IReadOnlyList<JournalEntry> ReadJournal(string sessionId)
    {
        var path = _paths.GetSessionJournalFile(sessionId);
        if (!File.Exists(path)) return Array.Empty<JournalEntry>();

        var entries = new List<JournalEntry>();
        foreach (var line in File.ReadLines(path, Encoding.UTF8))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var item = JsonSerializer.Deserialize<JournalEntry>(line, LineJsonOptions);
                if (item is not null) entries.Add(item);
            }
            catch
            {
                // Se o PC desligou exatamente no meio da gravação da última linha,
                // preservamos integralmente todas as linhas válidas anteriores.
            }
        }
        return entries;
    }

    public static void WriteAllTextWriteThrough(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var bytes = Encoding.UTF8.GetBytes(content);
        using var fs = new FileStream(
            path,
            FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            4096,
            FileOptions.WriteThrough);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }
}
