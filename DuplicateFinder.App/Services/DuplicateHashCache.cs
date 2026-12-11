using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text.Json;

namespace DuplicateFinder.Services;

public sealed class DuplicateHashCacheEntry
{
    public long FileSize { get; set; }
    public long LastWriteTimeUtcTicks { get; set; }
    public string PartialHashHex { get; set; } = string.Empty;
    public string? FullHashHex { get; set; }
    public long UpdatedUtcTicks { get; set; }
}

internal sealed class DuplicateHashCacheSnapshot
{
    public int SchemaVersion { get; set; } = 1;
    public Dictionary<string, DuplicateHashCacheEntry> Entries { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Bezpieczny wątkowo, kompresowany GZip dyskowy cache podpisów SHA-256 (częściowych i pełnych)
/// dla wyszukiwarki duplikatów. Wpis jest uznawany za ważny wyłącznie przy dokładnej zgodności
/// rozmiaru pliku (w bajtach) oraz czasu ostatniej modyfikacji (UTC ticks).
/// </summary>
public sealed class DuplicateHashCache
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly ConcurrentDictionary<string, DuplicateHashCacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _saveLock = new();
    private volatile bool _dirty;

    public string CachePath { get; }
    public int Count => _entries.Count;

    private DuplicateHashCache(string cachePath, Dictionary<string, DuplicateHashCacheEntry>? loadedEntries)
    {
        CachePath = cachePath;
        if (loadedEntries != null)
        {
            foreach (var kv in loadedEntries)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    _entries[kv.Key] = kv.Value;
            }
        }
    }

    public static string GetDefaultCachePath()
    {
        string root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DuplicateFinder",
            "Cache");
        return Path.Combine(root, "duplicate_hashes_v1.json.gz");
    }

    public static DuplicateHashCache LoadOrCreate(string? customCachePath = null)
    {
        string path = string.IsNullOrWhiteSpace(customCachePath)
            ? GetDefaultCachePath()
            : Path.GetFullPath(customCachePath);

        if (!File.Exists(path))
            return new DuplicateHashCache(path, null);

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            var snapshot = JsonSerializer.Deserialize<DuplicateHashCacheSnapshot>(gz, JsonOptions);
            return new DuplicateHashCache(path, snapshot?.Entries);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"[Duplikaty-Cache] Nie udało się wczytać cache '{path}': {ex.Message}. Tworzę pusty cache.", ex);
            return new DuplicateHashCache(path, null);
        }
    }

    private static string NormalizeKey(string filePath)
    {
        try
        {
            return Path.GetFullPath(filePath);
        }
        catch
        {
            return filePath;
        }
    }

    public bool TryGetPartialHash(
        string filePath,
        long fileSize,
        long lastWriteTimeUtcTicks,
        out string partialHashHex,
        out string? fullHashHex)
    {
        partialHashHex = string.Empty;
        fullHashHex = null;

        string key = NormalizeKey(filePath);
        if (!_entries.TryGetValue(key, out var entry))
            return false;

        if (entry.FileSize != fileSize || entry.LastWriteTimeUtcTicks != lastWriteTimeUtcTicks)
            return false;

        if (string.IsNullOrEmpty(entry.PartialHashHex))
            return false;

        partialHashHex = entry.PartialHashHex;
        if (!string.IsNullOrEmpty(entry.FullHashHex))
            fullHashHex = entry.FullHashHex;

        return true;
    }

    public bool TryGetFullHash(
        string filePath,
        long fileSize,
        long lastWriteTimeUtcTicks,
        out string fullHashHex)
    {
        fullHashHex = string.Empty;

        string key = NormalizeKey(filePath);
        if (!_entries.TryGetValue(key, out var entry))
            return false;

        if (entry.FileSize != fileSize || entry.LastWriteTimeUtcTicks != lastWriteTimeUtcTicks)
            return false;

        if (string.IsNullOrEmpty(entry.FullHashHex))
            return false;

        fullHashHex = entry.FullHashHex;
        return true;
    }

    public void SetPartialHash(string filePath, long fileSize, long lastWriteTimeUtcTicks, string partialHashHex)
    {
        string key = NormalizeKey(filePath);
        long nowTicks = DateTime.UtcNow.Ticks;

        _entries.AddOrUpdate(
            key,
            _ => new DuplicateHashCacheEntry
            {
                FileSize = fileSize,
                LastWriteTimeUtcTicks = lastWriteTimeUtcTicks,
                PartialHashHex = partialHashHex,
                FullHashHex = null,
                UpdatedUtcTicks = nowTicks
            },
            (_, existing) =>
            {
                string? preservedFull = existing.FileSize == fileSize && existing.LastWriteTimeUtcTicks == lastWriteTimeUtcTicks
                    ? existing.FullHashHex
                    : null;

                return new DuplicateHashCacheEntry
                {
                    FileSize = fileSize,
                    LastWriteTimeUtcTicks = lastWriteTimeUtcTicks,
                    PartialHashHex = partialHashHex,
                    FullHashHex = preservedFull,
                    UpdatedUtcTicks = nowTicks
                };
            });

        _dirty = true;
    }

    public void SetFullHash(
        string filePath,
        long fileSize,
        long lastWriteTimeUtcTicks,
        string partialHashHex,
        string fullHashHex)
    {
        string key = NormalizeKey(filePath);
        _entries[key] = new DuplicateHashCacheEntry
        {
            FileSize = fileSize,
            LastWriteTimeUtcTicks = lastWriteTimeUtcTicks,
            PartialHashHex = string.IsNullOrEmpty(partialHashHex) ? fullHashHex : partialHashHex,
            FullHashHex = fullHashHex,
            UpdatedUtcTicks = DateTime.UtcNow.Ticks
        };
        _dirty = true;
    }

    public void Save()
    {
        if (!_dirty)
            return;

        lock (_saveLock)
        {
            if (!_dirty)
                return;

            string? dir = Path.GetDirectoryName(CachePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var snapshot = new DuplicateHashCacheSnapshot
            {
                SchemaVersion = 1,
                Entries = new Dictionary<string, DuplicateHashCacheEntry>(_entries, StringComparer.OrdinalIgnoreCase)
            };

            string tempPath = CachePath + ".tmp." + Environment.ProcessId;
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
                {
                    JsonSerializer.Serialize(gz, snapshot, JsonOptions);
                }

                File.Move(tempPath, CachePath, overwrite: true);
                _dirty = false;
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch
                {
                    // Ignoruj błąd czyszczenia pliku tymczasowego
                }
                throw;
            }
        }
    }

    public void Clear()
    {
        lock (_saveLock)
        {
            _entries.Clear();
            _dirty = false;

            if (File.Exists(CachePath))
                File.Delete(CachePath);
        }
    }
}
