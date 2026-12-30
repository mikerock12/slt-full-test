namespace SltFullTest.Core;

public sealed class AppPaths
{
    public string RootDirectory { get; }
    public string SessionsDirectory => Path.Combine(RootDirectory, "sessions");
    public string QuarantineDirectory => Path.Combine(RootDirectory, "quarantine");
    public string EnginesDirectory => Path.Combine(RootDirectory, "engines");
    public string WinReOfflineDirectory => Path.Combine(RootDirectory, "winre-offline");
    public string QuarantineIndexFile => Path.Combine(QuarantineDirectory, "quarantine-index.json");
    public string AllowlistFile => Path.Combine(RootDirectory, "allowlist.json");
    public string LatestSessionPointerFile => Path.Combine(RootDirectory, "latest-session.txt");

    public AppPaths(string? customRoot = null)
    {
        RootDirectory = string.IsNullOrWhiteSpace(customRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SLTFullTest")
            : customRoot;
    }

    public string GetSessionDirectory(string sessionId) => Path.Combine(SessionsDirectory, SanitizeId(sessionId));
    public string GetSessionStateFile(string sessionId) => Path.Combine(GetSessionDirectory(sessionId), "session-state.json");
    public string GetSessionJournalFile(string sessionId) => Path.Combine(GetSessionDirectory(sessionId), "journal.jsonl");
    public string GetEngineDirectory(string engineId) => Path.Combine(EnginesDirectory, SanitizeId(engineId));

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(RootDirectory);
        Directory.CreateDirectory(SessionsDirectory);
        Directory.CreateDirectory(QuarantineDirectory);
        Directory.CreateDirectory(EnginesDirectory);
        Directory.CreateDirectory(WinReOfflineDirectory);
    }

    private static string SanitizeId(string id)
    {
        var clean = new string(id.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
        if (string.IsNullOrWhiteSpace(clean))
            throw new ArgumentException("Identificador inválido.", nameof(id));
        return clean;
    }
}
