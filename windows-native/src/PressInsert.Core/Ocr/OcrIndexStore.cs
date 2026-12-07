using System.Text.Json;
using PressInsert.Core.Contracts;

namespace PressInsert.Core.Ocr;

/// <summary>
/// Thread-safe sidecar OCR cache stored at <c>pi-ocr-cache.json</c> inside the PressInsert data directory,
/// keeping the upstream <c>pi.db</c> SQLite schema 100% untouched.
/// Cache entries automatically invalidate whenever file length or UTC last-write timestamp changes.
/// </summary>
public sealed class OcrIndexStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly Lock _sync = new();
    private readonly string _cacheFilePath;
    private readonly Dictionary<string, OcrCacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    public OcrIndexStore(string cacheFilePath)
    {
        if (string.IsNullOrWhiteSpace(cacheFilePath))
        {
            throw new ArgumentException("OCR cache file path must not be empty.", nameof(cacheFilePath));
        }

        _cacheFilePath = Path.GetFullPath(cacheFilePath);
    }

    public string CacheFilePath => _cacheFilePath;

    public bool TryGetValidText(string? imagePath, out string extractedText)
    {
        extractedText = string.Empty;
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return false;
        }

        if (!TryGetFileSignature(imagePath, out var normalizedPath, out var length, out var lastWriteUtcTicks))
        {
            return false;
        }

        lock (_sync)
        {
            EnsureLoadedLocked();
            if (!_entries.TryGetValue(normalizedPath, out var entry))
            {
                return false;
            }

            if (entry.FileLength != length || entry.LastWriteUtcTicks != lastWriteUtcTicks)
            {
                _entries.Remove(normalizedPath);
                PersistLocked();
                return false;
            }

            extractedText = entry.ExtractedText;
            return true;
        }
    }

    public string? GetValidTextOrNull(string? imagePath) =>
        TryGetValidText(imagePath, out var text) ? text : null;

    public bool SetText(string imagePath, string? extractedText)
    {
        if (!TryGetFileSignature(imagePath, out var normalizedPath, out var length, out var lastWriteUtcTicks))
        {
            return false;
        }

        var normalizedText = (extractedText ?? string.Empty).Trim();
        var entry = new OcrCacheEntry(
            normalizedPath,
            length,
            lastWriteUtcTicks,
            normalizedText,
            DateTimeOffset.UtcNow.UtcTicks);

        lock (_sync)
        {
            EnsureLoadedLocked();
            _entries[normalizedPath] = entry;
            PersistLocked();
            return true;
        }
    }

    public bool Remove(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return false;
        }

        var normalizedPath = NormalizePath(imagePath);
        lock (_sync)
        {
            EnsureLoadedLocked();
            if (!_entries.Remove(normalizedPath))
            {
                return false;
            }

            PersistLocked();
            return true;
        }
    }

    public IReadOnlyList<OcrCacheEntry> GetAllEntries()
    {
        lock (_sync)
        {
            EnsureLoadedLocked();
            return _entries.Values.ToList();
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _entries.Clear();
            _loaded = true;
            PersistLocked();
        }
    }

    private void EnsureLoadedLocked()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        if (!File.Exists(_cacheFilePath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_cacheFilePath);
            var payload = JsonSerializer.Deserialize<OcrCacheFilePayload>(json, JsonOptions);
            if (payload?.Entries is null)
            {
                return;
            }

            foreach (var entry in payload.Entries)
            {
                if (!string.IsNullOrWhiteSpace(entry.FilePath))
                {
                    _entries[NormalizePath(entry.FilePath)] = entry;
                }
            }
        }
        catch
        {
            // Corrupted sidecar cache never breaks app startup; treat as empty cache.
            _entries.Clear();
        }
    }

    private void PersistLocked()
    {
        string? tempPath = null;
        try
        {
            var dir = Path.GetDirectoryName(_cacheFilePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var payload = new OcrCacheFilePayload(1, _entries.Values.OrderBy(e => e.FilePath, StringComparer.OrdinalIgnoreCase).ToList());
            var json = JsonSerializer.Serialize(payload, JsonOptions);
            tempPath = $"{_cacheFilePath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _cacheFilePath, overwrite: true);
            tempPath = null;
        }
        catch
        {
            // Sidecar persistence is best-effort; never crash caller if disk is temporarily busy.
            if (!string.IsNullOrEmpty(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Ignore cleanup errors.
                }
            }
        }
    }

    private static bool TryGetFileSignature(
        string imagePath,
        out string normalizedPath,
        out long length,
        out long lastWriteUtcTicks)
    {
        normalizedPath = string.Empty;
        length = 0;
        lastWriteUtcTicks = 0;

        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return false;
        }

        try
        {
            normalizedPath = NormalizePath(imagePath);
            var info = new FileInfo(normalizedPath);
            if (!info.Exists)
            {
                return false;
            }

            length = info.Length;
            lastWriteUtcTicks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim());
        }
        catch
        {
            return path.Trim();
        }
    }

    private sealed record OcrCacheFilePayload(int Version, IReadOnlyList<OcrCacheEntry> Entries);
}
