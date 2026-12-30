using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SltFullTest.Core;

/// <summary>
/// Gerencia quarentena isolada (.sltq com cabeçalho neutro e máscara XOR reversível),
/// exclusão permanente e lista de permissão indefinida por SHA-256 + caminho.
/// </summary>
public sealed class QuarantineManager
{
    private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("SLTQ01\0\0");
    private const byte NeutralMask = 0x5A;

    private readonly AppPaths _paths;
    private readonly object _gate = new();

    public QuarantineManager(AppPaths paths)
    {
        _paths = paths;
        _paths.EnsureDirectories();
    }

    public static string ComputeSha256(string filePath)
    {
        using var fs = File.OpenRead(filePath);
        var hash = SHA256.HashData(fs);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public IReadOnlyList<QuarantineRecord> ListQuarantine()
    {
        lock (_gate)
        {
            return LoadQuarantineInternal();
        }
    }

    public IReadOnlyList<AllowlistRecord> ListAllowlist()
    {
        lock (_gate)
        {
            return LoadAllowlistInternal();
        }
    }

    public bool IsAllowed(string filePath, string? sha256 = null)
    {
        lock (_gate)
        {
            var normalizedPath = NormalizePath(filePath);
            var normalizedHash = sha256?.Trim().ToLowerInvariant();
            var list = LoadAllowlistInternal();
            return list.Any(a =>
                (!string.IsNullOrWhiteSpace(normalizedHash) && string.Equals(a.Sha256, normalizedHash, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(NormalizePath(a.FilePath), normalizedPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    public QuarantineRecord QuarantineFile(string filePath, string threatName, string engine)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Arquivo para quarentena não encontrado.", filePath);

        lock (_gate)
        {
            var fullPath = Path.GetFullPath(filePath);
            var sha256 = ComputeSha256(fullPath);
            var size = new FileInfo(fullPath).Length;
            var qid = $"q-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
            var vaultFile = Path.Combine(_paths.QuarantineDirectory, qid + ".sltq");

            // Encapsula em formato não executável .sltq
            using (var src = File.OpenRead(fullPath))
            using (var dst = new FileStream(vaultFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough))
            {
                dst.Write(MagicHeader, 0, MagicHeader.Length);
                var buffer = new byte[81920];
                int read;
                while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (var i = 0; i < read; i++)
                        buffer[i] ^= NeutralMask;
                    dst.Write(buffer, 0, read);
                }
                dst.Flush(flushToDisk: true);
            }

            // Remove o arquivo original após garantir gravação íntegra no cofre
            File.SetAttributes(fullPath, FileAttributes.Normal);
            File.Delete(fullPath);

            var record = new QuarantineRecord
            {
                QuarantineId = qid,
                OriginalPath = fullPath,
                VaultFilePath = vaultFile,
                ThreatName = threatName,
                Engine = engine,
                Sha256 = sha256,
                OriginalSizeBytes = size,
                QuarantinedAtUtc = DateTimeOffset.UtcNow,
                IsActive = true,
                StatusNote = "Isolado em quarentena (.sltq)"
            };

            var records = LoadQuarantineInternal();
            records.Insert(0, record);
            SaveQuarantineInternal(records);
            return record;
        }
    }

    public string RestoreFromQuarantine(string quarantineId, string? targetPathOverride = null)
    {
        lock (_gate)
        {
            var records = LoadQuarantineInternal();
            var idx = records.FindIndex(r => r.QuarantineId == quarantineId);
            if (idx < 0) throw new KeyNotFoundException($"Registro de quarentena '{quarantineId}' não encontrado.");

            var rec = records[idx];
            if (!File.Exists(rec.VaultFilePath))
                throw new FileNotFoundException("Arquivo isolado no cofre não encontrado.", rec.VaultFilePath);

            var destPath = string.IsNullOrWhiteSpace(targetPathOverride) ? rec.OriginalPath : Path.GetFullPath(targetPathOverride);
            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrWhiteSpace(destDir)) Directory.CreateDirectory(destDir);

            using (var src = File.OpenRead(rec.VaultFilePath))
            {
                var header = new byte[MagicHeader.Length];
                var hRead = src.Read(header, 0, header.Length);
                if (hRead != MagicHeader.Length || !header.SequenceEqual(MagicHeader))
                    throw new InvalidDataException("Cabeçalho .sltq inválido no cofre de quarentena.");

                var tempOut = destPath + ".sltrestore";
                using (var dst = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.WriteThrough))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        for (var i = 0; i < read; i++)
                            buffer[i] ^= NeutralMask;
                        dst.Write(buffer, 0, read);
                    }
                    dst.Flush(flushToDisk: true);
                }

                var restoredHash = ComputeSha256(tempOut);
                if (!string.Equals(restoredHash, rec.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(tempOut);
                    throw new InvalidDataException("Integridade SHA-256 divergente ao restaurar arquivo da quarentena.");
                }

                File.Move(tempOut, destPath, overwrite: true);
            }

            File.Delete(rec.VaultFilePath);
            records[idx] = rec with { IsActive = false, StatusNote = $"Restaurado para {destPath}" };
            SaveQuarantineInternal(records);
            return destPath;
        }
    }

    public void DeletePermanently(string? originalPath, string? quarantineId = null)
    {
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath))
            {
                File.SetAttributes(originalPath, FileAttributes.Normal);
                File.Delete(originalPath);
            }

            if (!string.IsNullOrWhiteSpace(quarantineId))
            {
                var records = LoadQuarantineInternal();
                var idx = records.FindIndex(r => r.QuarantineId == quarantineId);
                if (idx >= 0)
                {
                    var rec = records[idx];
                    if (File.Exists(rec.VaultFilePath)) File.Delete(rec.VaultFilePath);
                    records[idx] = rec with { IsActive = false, StatusNote = "Excluído permanentemente pelo usuário" };
                    SaveQuarantineInternal(records);
                }
            }
        }
    }

    public AllowlistRecord AllowIndefinitely(string filePath, string? sha256 = null, string? reason = null, string? quarantineId = null)
    {
        lock (_gate)
        {
            string resolvedPath = Path.GetFullPath(filePath);
            string resolvedHash = sha256?.Trim().ToLowerInvariant() ?? "";

            if (!string.IsNullOrWhiteSpace(quarantineId))
            {
                var qList = LoadQuarantineInternal();
                var qItem = qList.FirstOrDefault(r => r.QuarantineId == quarantineId);
                if (qItem is not null)
                {
                    if (string.IsNullOrWhiteSpace(resolvedHash))
                        resolvedHash = qItem.Sha256;
                    if (qItem.IsActive && File.Exists(qItem.VaultFilePath))
                        resolvedPath = RestoreFromQuarantine(quarantineId, resolvedPath);
                }
            }

            if (string.IsNullOrWhiteSpace(resolvedHash) && File.Exists(resolvedPath))
                resolvedHash = ComputeSha256(resolvedPath);

            var allowlist = LoadAllowlistInternal();
            var existing = allowlist.FirstOrDefault(a =>
                (!string.IsNullOrWhiteSpace(resolvedHash) && string.Equals(a.Sha256, resolvedHash, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(NormalizePath(a.FilePath), NormalizePath(resolvedPath), StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
                return existing;

            var entry = new AllowlistRecord
            {
                Id = $"allow-{Guid.NewGuid().ToString("N")[..8]}",
                FilePath = resolvedPath,
                Sha256 = resolvedHash,
                Reason = string.IsNullOrWhiteSpace(reason) ? "Permitido indefinidamente neste dispositivo" : reason.Trim(),
                AllowedAtUtc = DateTimeOffset.UtcNow
            };
            allowlist.Insert(0, entry);
            SaveAllowlistInternal(allowlist);
            return entry;
        }
    }

    public bool RevokeAllowlist(string allowlistId)
    {
        lock (_gate)
        {
            var allowlist = LoadAllowlistInternal();
            var removed = allowlist.RemoveAll(a => a.Id == allowlistId) > 0;
            if (removed) SaveAllowlistInternal(allowlist);
            return removed;
        }
    }

    private List<QuarantineRecord> LoadQuarantineInternal()
    {
        if (!File.Exists(_paths.QuarantineIndexFile)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<QuarantineRecord>>(File.ReadAllText(_paths.QuarantineIndexFile, Encoding.UTF8), SessionJournal.JsonOptions) ?? new();
        }
        catch
        {
            return new();
        }
    }

    private void SaveQuarantineInternal(List<QuarantineRecord> records)
    {
        var tmp = _paths.QuarantineIndexFile + ".tmp";
        SessionJournal.WriteAllTextWriteThrough(tmp, JsonSerializer.Serialize(records, SessionJournal.JsonOptions));
        File.Move(tmp, _paths.QuarantineIndexFile, overwrite: true);
    }

    private List<AllowlistRecord> LoadAllowlistInternal()
    {
        if (!File.Exists(_paths.AllowlistFile)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<AllowlistRecord>>(File.ReadAllText(_paths.AllowlistFile, Encoding.UTF8), SessionJournal.JsonOptions) ?? new();
        }
        catch
        {
            return new();
        }
    }

    private void SaveAllowlistInternal(List<AllowlistRecord> records)
    {
        var tmp = _paths.AllowlistFile + ".tmp";
        SessionJournal.WriteAllTextWriteThrough(tmp, JsonSerializer.Serialize(records, SessionJournal.JsonOptions));
        File.Move(tmp, _paths.AllowlistFile, overwrite: true);
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path).TrimEnd('\\', '/').ToLowerInvariant(); }
        catch { return path.Trim().ToLowerInvariant(); }
    }
}
