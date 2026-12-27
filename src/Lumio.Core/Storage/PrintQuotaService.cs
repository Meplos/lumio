using System.Text.Json;

namespace Lumio.Core.Storage;

/// <summary>
/// Persistent counter of actually printed sheets (10x15 cm sheets, including double-strip sheets).
/// Stored in its own file, separate from settings.json, and mirrored to a backup file so a crash,
/// power cut or restart can never reset the counter. Only <see cref="Reset"/> clears it.
/// </summary>
public sealed class PrintQuotaService
{
    private sealed record QuotaFile(int Used);

    private readonly string _filePath;
    private readonly string _backupPath;
    private readonly object _lock = new();

    public PrintQuotaService(string? filePath = null)
    {
        _filePath = filePath ?? LumioDataFolder.Resolve(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Lumio",
            "print-quota.json");
        _backupPath = _filePath + ".bak";
        Used = LoadUsed();
    }

    /// <summary>Number of sheets printed since the last admin reset.</summary>
    public int Used { get; private set; }

    public string FilePath => _filePath;

    public event EventHandler? Changed;

    public int Remaining(int limit) => Math.Max(0, limit - Used);

    public bool CanPrint(int sheets, int limit, bool quotaEnabled)
    {
        if (sheets <= 0)
            return false;
        return !quotaEnabled || Used + sheets <= limit;
    }

    /// <summary>How many of the requested sheets may still be printed within the quota.</summary>
    public int ClampToQuota(int requested, int limit, bool quotaEnabled)
    {
        if (requested <= 0)
            return 0;
        return quotaEnabled ? Math.Min(requested, Remaining(limit)) : requested;
    }

    /// <summary>
    /// Call only after the printer accepted the job, once per sheet. A failed print must never be recorded.
    /// </summary>
    public void RecordPrintedSheets(int sheets = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sheets);

        lock (_lock)
        {
            Used += sheets;
            Persist();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Voluntary admin reset. Writes zero to both copies immediately.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            Used = 0;
            Persist();
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private int LoadUsed()
    {
        lock (_lock)
        {
            var primary = TryRead(_filePath);
            var backup = TryRead(_backupPath);
            // Taking the higher valid value guarantees an interrupted write never lowers the counter.
            return Math.Max(primary ?? 0, backup ?? 0);
        }
    }

    private static int? TryRead(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var parsed = JsonSerializer.Deserialize<QuotaFile>(File.ReadAllText(path));
            return parsed is { Used: >= 0 } ? parsed.Used : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void Persist()
    {
        var payload = JsonSerializer.Serialize(new QuotaFile(Used));
        try
        {
            WriteAtomic(_filePath, payload);
            WriteAtomic(_backupPath, payload);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the in-memory counter; the next successful write catches up. Do not crash the booth.
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tempPath = path + ".tmp";
        var bytes = System.Text.Encoding.UTF8.GetBytes(content);
        using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        File.Move(tempPath, path, overwrite: true);
    }
}
