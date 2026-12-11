using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DuplicateFinder.Models;

namespace DuplicateFinder.Services;

/// <summary>
/// Wielowątkowy silnik wykrywania identycznych duplikatów (100% dokładności na podstawie zawartości):
/// Etap 1: Grupowanie po dokładnym rozmiarze w bajtach
/// Etap 2: Równoległy częściowy hash (początek + środek + koniec)
/// Etap 3: Równoległy pełny hash SHA-256 całego pliku
/// Etap 4: Opcjonalna równoległa weryfikacja bajt-po-bajcie (eliminacja teoretycznych kolizji hashy)
/// </summary>
public sealed class DuplicateFinderService
{
    private const int PartialChunkSize = 16 * 1024;
    private const int SmallFileDirectFullHashThreshold = 64 * 1024;
    private const int StreamBufferSize = 128 * 1024;

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".m4a", ".mp4", ".mpa", ".wav", ".ogg", ".opus", ".wma", ".aac", ".ape", ".aiff", ".aif"
    };

    private sealed class FileEntry
    {
        public string FilePath { get; init; } = string.Empty;
        public long Length { get; init; }
        public DateTime LastWriteTime { get; init; }
        public long LastWriteTimeUtcTicks { get; init; }
        public string PartialHashHex { get; set; } = string.Empty;
        public string FullHashHex { get; set; } = string.Empty;
        public bool HasFullHash { get; set; }
    }

    public async Task<DuplicateScanResult> FindDuplicatesAsync(
        DuplicateScanOptions options,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.RootFolder) || !Directory.Exists(options.RootFolder))
            throw new DirectoryNotFoundException($"Wskazany folder nie istnieje: {options.RootFolder}");

        int dop = Math.Clamp(options.MaxDegreeOfParallelism, 1, 32);

        return await Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            var stageSw = Stopwatch.StartNew();
            long skippedInaccessible = 0;
            int loggedInaccessibleCount = 0;
            long totalFilesScanned = 0;
            long cachePartialHits = 0;
            long cacheFullHits = 0;
            long computedPartial = 0;
            long computedFull = 0;
            long lastReportMs = -1000;

            DuplicateHashCache? hashCache = options.UseHashCache
                ? DuplicateHashCache.LoadOrCreate(options.CustomCachePath)
                : null;

            AppLogger.Info(
                $"[Duplikaty] Start: folder='{options.RootFolder}', podkatalogi={options.IncludeSubdirectories}, " +
                $"tylkoAudio={options.OnlyAudioFiles}, pomijajPuste={options.SkipEmptyFiles}, " +
                $"bajtPoBajcie={options.VerifyByteByByte}, wątki={dop}, " +
                $"cache={(hashCache != null ? $"TAK ({hashCache.Count:N0} wpisów)" : "NIE")}");

            void LogInaccessible(string path, Exception ex)
            {
                Interlocked.Increment(ref skippedInaccessible);
                int c = Interlocked.Increment(ref loggedInaccessibleCount);
                if (c <= 10)
                    AppLogger.Warn($"[Duplikaty] Pominięto niedostępny plik '{path}': {ex.Message}");
            }

            void SaveCacheCheckpoint(string reason)
            {
                if (hashCache == null)
                    return;
                try
                {
                    var saveSw = Stopwatch.StartNew();
                    hashCache.Save();
                    saveSw.Stop();
                    AppLogger.Info($"[Duplikaty-Cache] Zapisano cache ({reason}): wpisy={hashCache.Count:N0}, czas={saveSw.ElapsedMilliseconds}ms, plik='{hashCache.CachePath}'");
                }
                catch (Exception ex)
                {
                    AppLogger.Warn($"[Duplikaty-Cache] Nie udało się zapisać cache ({reason}): {ex.Message}", ex);
                }
            }

            void ReportProgress(DuplicateScanStage stage, string description, int processed, int total, bool force = false)
            {
                if (progress == null)
                    return;

                long now = sw.ElapsedMilliseconds;
                if (!force && now - lastReportMs < 80)
                    return;

                lastReportMs = now;
                progress.Report(new DuplicateScanProgress
                {
                    Stage = stage,
                    StageDescription = description,
                    ProcessedCount = processed,
                    TotalCount = total,
                    TotalFilesScanned = Interlocked.Read(ref totalFilesScanned)
                });
            }

            try
            {
                // Etap 1: Szybka enumeracja i grupowanie po rozmiarze w bajtach
                ReportProgress(DuplicateScanStage.Enumerating, "Etap 1/4: Skanowanie listy plików i rozmiarów…", 0, 0, force: true);

                var enumOptions = new EnumerationOptions
                {
                    RecurseSubdirectories = options.IncludeSubdirectories,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
                };

                var sizeBuckets = new Dictionary<long, List<FileEntry>>();
                foreach (string path in Directory.EnumerateFiles(options.RootFolder, "*", enumOptions))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (options.OnlyAudioFiles && !AudioExtensions.Contains(Path.GetExtension(path)))
                        continue;

                    FileEntry entry;
                    try
                    {
                        var fi = new FileInfo(path);
                        long len = fi.Length;
                        if (options.SkipEmptyFiles && len == 0)
                        {
                            totalFilesScanned++;
                            ReportProgress(DuplicateScanStage.Enumerating, $"Etap 1/4: Zeskanowano {totalFilesScanned:N0} plików…", 0, 0);
                            continue;
                        }

                        entry = new FileEntry
                        {
                            FilePath = path,
                            Length = len,
                            LastWriteTime = fi.LastWriteTime,
                            LastWriteTimeUtcTicks = fi.LastWriteTimeUtc.Ticks
                        };
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        LogInaccessible(path, ex);
                        continue;
                    }

                    totalFilesScanned++;
                    if (!sizeBuckets.TryGetValue(entry.Length, out var list))
                    {
                        list = new List<FileEntry>(2);
                        sizeBuckets[entry.Length] = list;
                    }
                    list.Add(entry);

                    ReportProgress(DuplicateScanStage.Enumerating, $"Etap 1/4: Zeskanowano {totalFilesScanned:N0} plików…", 0, 0);
                }

                var sizeCandidates = new List<FileEntry>();
                foreach (var bucket in sizeBuckets.Values)
                {
                    if (bucket.Count >= 2)
                        sizeCandidates.AddRange(bucket);
                }
                sizeBuckets.Clear();

                long sizeCandidateCount = sizeCandidates.Count;
                AppLogger.Info($"[Duplikaty] Etap 1/4 zakończony ({stageSw.ElapsedMilliseconds}ms): pliki={totalFilesScanned:N0}, kandydaciPoRozmiarze={sizeCandidateCount:N0}, pominięte={skippedInaccessible:N0}.");

                if (sizeCandidates.Count == 0)
                {
                    sw.Stop();
                    ReportProgress(DuplicateScanStage.Completed, "Zakończono: brak duplikatów.", 1, 1, force: true);
                    return new DuplicateScanResult
                    {
                        RootFolder = options.RootFolder,
                        TotalFilesScanned = totalFilesScanned,
                        SizeCandidateCount = 0,
                        PartialHashCandidateCount = 0,
                        FullHashEvaluatedCount = 0,
                        SkippedInaccessibleCount = skippedInaccessible,
                        CacheEntriesTotal = hashCache?.Count ?? 0,
                        Elapsed = sw.Elapsed
                    };
                }

                // Etap 2: Wielowątkowe obliczanie szybkiego hasha częściowego (z wykorzystaniem cache)
                stageSw.Restart();
                ReportProgress(DuplicateScanStage.PartialHashing, $"Etap 2/4: Szybki podpis fragmentów ({sizeCandidates.Count:N0} kandydatów)…", 0, sizeCandidates.Count, force: true);

                var stage2Results = new FileEntry?[sizeCandidates.Count];
                int stage2Done = 0;

                await Parallel.ForEachAsync(
                    Enumerable.Range(0, sizeCandidates.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = cancellationToken },
                    async (index, ct) =>
                    {
                        FileEntry item = sizeCandidates[index];
                        try
                        {
                            if (hashCache != null && hashCache.TryGetPartialHash(
                                item.FilePath,
                                item.Length,
                                item.LastWriteTimeUtcTicks,
                                out string cachedPartial,
                                out string? cachedFull))
                            {
                                item.PartialHashHex = cachedPartial;
                                if (!string.IsNullOrEmpty(cachedFull))
                                {
                                    item.FullHashHex = cachedFull;
                                    item.HasFullHash = true;
                                }
                                Interlocked.Increment(ref cachePartialHits);
                            }
                            else if (item.Length <= SmallFileDirectFullHashThreshold)
                            {
                                string fullHash = await ComputeFullSha256Async(item.FilePath, ct).ConfigureAwait(false);
                                item.FullHashHex = fullHash;
                                item.PartialHashHex = fullHash;
                                item.HasFullHash = true;
                                Interlocked.Increment(ref computedPartial);
                                hashCache?.SetFullHash(item.FilePath, item.Length, item.LastWriteTimeUtcTicks, fullHash, fullHash);
                            }
                            else
                            {
                                string partialHash = await ComputePartialSha256Async(item.FilePath, item.Length, ct).ConfigureAwait(false);
                                item.PartialHashHex = partialHash;
                                Interlocked.Increment(ref computedPartial);
                                hashCache?.SetPartialHash(item.FilePath, item.Length, item.LastWriteTimeUtcTicks, partialHash);
                            }

                            stage2Results[index] = item;
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        {
                            LogInaccessible(item.FilePath, ex);
                        }
                        finally
                        {
                            int done = Interlocked.Increment(ref stage2Done);
                            ReportProgress(DuplicateScanStage.PartialHashing, $"Etap 2/4: Podpis fragmentów {done:N0}/{sizeCandidates.Count:N0}…", done, sizeCandidates.Count);
                        }
                    }).ConfigureAwait(false);

                SaveCacheCheckpoint("po Etapie 2");

                var partialBuckets = new Dictionary<(long Length, string PartialHash), List<FileEntry>>();
                foreach (var item in stage2Results)
                {
                    if (item == null)
                        continue;

                    var key = (item.Length, item.PartialHashHex);
                    if (!partialBuckets.TryGetValue(key, out var list))
                    {
                        list = new List<FileEntry>(2);
                        partialBuckets[key] = list;
                    }
                    list.Add(item);
                }

                var survivingPartial = new List<FileEntry>();
                var needFullHash = new List<FileEntry>();
                foreach (var bucket in partialBuckets.Values)
                {
                    if (bucket.Count < 2)
                        continue;

                    foreach (var item in bucket)
                    {
                        survivingPartial.Add(item);
                        if (!item.HasFullHash)
                            needFullHash.Add(item);
                    }
                }
                partialBuckets.Clear();

                long partialHashCandidateCount = survivingPartial.Count;
                AppLogger.Info(
                    $"[Duplikaty] Etap 2/4 zakończony ({stageSw.ElapsedMilliseconds}ms): ocalało={partialHashCandidateCount:N0}, " +
                    $"cacheHits={cachePartialHits:N0}, obliczone={computedPartial:N0}, doPełnegoHasha={needFullHash.Count:N0}.");

                if (survivingPartial.Count == 0)
                {
                    sw.Stop();
                    ReportProgress(DuplicateScanStage.Completed, "Zakończono: brak duplikatów.", 1, 1, force: true);
                    return new DuplicateScanResult
                    {
                        RootFolder = options.RootFolder,
                        TotalFilesScanned = totalFilesScanned,
                        SizeCandidateCount = sizeCandidateCount,
                        PartialHashCandidateCount = 0,
                        FullHashEvaluatedCount = 0,
                        SkippedInaccessibleCount = skippedInaccessible,
                        CachePartialHits = cachePartialHits,
                        CacheFullHits = cacheFullHits,
                        ComputedPartialCount = computedPartial,
                        ComputedFullCount = computedFull,
                        CacheEntriesTotal = hashCache?.Count ?? 0,
                        Elapsed = sw.Elapsed
                    };
                }

                // Etap 3: Wielowątkowy pełny hash SHA-256 całego pliku (z wykorzystaniem cache)
                stageSw.Restart();
                long fullHashEvaluated = survivingPartial.Count;
                if (needFullHash.Count > 0)
                {
                    ReportProgress(DuplicateScanStage.FullHashing, $"Etap 3/4: Pełny SHA-256 ({needFullHash.Count:N0} plików)…", 0, needFullHash.Count, force: true);
                    int stage3Done = 0;

                    await Parallel.ForEachAsync(
                        needFullHash,
                        new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = cancellationToken },
                        async (item, ct) =>
                        {
                            try
                            {
                                if (hashCache != null && hashCache.TryGetFullHash(
                                    item.FilePath,
                                    item.Length,
                                    item.LastWriteTimeUtcTicks,
                                    out string cachedFull))
                                {
                                    item.FullHashHex = cachedFull;
                                    item.HasFullHash = true;
                                    Interlocked.Increment(ref cacheFullHits);
                                }
                                else
                                {
                                    string fullHash = await ComputeFullSha256Async(item.FilePath, ct).ConfigureAwait(false);
                                    item.FullHashHex = fullHash;
                                    item.HasFullHash = true;
                                    Interlocked.Increment(ref computedFull);
                                    hashCache?.SetFullHash(item.FilePath, item.Length, item.LastWriteTimeUtcTicks, item.PartialHashHex, fullHash);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                            {
                                LogInaccessible(item.FilePath, ex);
                            }
                            finally
                            {
                                int done = Interlocked.Increment(ref stage3Done);
                                ReportProgress(DuplicateScanStage.FullHashing, $"Etap 3/4: Pełny SHA-256 {done:N0}/{needFullHash.Count:N0}…", done, needFullHash.Count);
                            }
                        }).ConfigureAwait(false);

                    SaveCacheCheckpoint("po Etapie 3");
                }

                var fullBuckets = new Dictionary<(long Length, string FullHash), List<FileEntry>>();
                foreach (var item in survivingPartial)
                {
                    if (!item.HasFullHash || string.IsNullOrEmpty(item.FullHashHex))
                        continue;

                    var key = (item.Length, item.FullHashHex);
                    if (!fullBuckets.TryGetValue(key, out var list))
                    {
                        list = new List<FileEntry>(2);
                        fullBuckets[key] = list;
                    }
                    list.Add(item);
                }

                var candidateGroups = fullBuckets.Values.Where(g => g.Count >= 2).ToList();
                fullBuckets.Clear();

                AppLogger.Info(
                    $"[Duplikaty] Etap 3/4 zakończony ({stageSw.ElapsedMilliseconds}ms): grupyKandydatów={candidateGroups.Count:N0}, " +
                    $"cacheHits={cacheFullHits:N0}, obliczone={computedFull:N0}.");

                // Etap 4: Równoległa weryfikacja bajt-po-bajcie dla 100% pewności
                stageSw.Restart();
                var verifiedClusters = new List<(List<FileEntry> Entries, bool ByteVerified)>();
                if (candidateGroups.Count > 0)
                {
                    if (options.VerifyByteByByte)
                    {
                        ReportProgress(DuplicateScanStage.ByteVerifying, $"Etap 4/4: Weryfikacja bajt-po-bajcie ({candidateGroups.Count:N0} grup)…", 0, candidateGroups.Count, force: true);
                        var clusterResults = new List<List<FileEntry>>[candidateGroups.Count];
                        int stage4Done = 0;

                        await Parallel.ForEachAsync(
                            Enumerable.Range(0, candidateGroups.Count),
                            new ParallelOptions { MaxDegreeOfParallelism = dop, CancellationToken = cancellationToken },
                            async (groupIdx, ct) =>
                            {
                                var group = candidateGroups[groupIdx];
                                var subClusters = new List<List<FileEntry>>();

                                foreach (var candidate in group)
                                {
                                    ct.ThrowIfCancellationRequested();
                                    bool placed = false;

                                    foreach (var cluster in subClusters)
                                    {
                                        try
                                        {
                                            if (await AreFilesByteIdenticalAsync(cluster[0].FilePath, candidate.FilePath, ct).ConfigureAwait(false))
                                            {
                                                cluster.Add(candidate);
                                                placed = true;
                                                break;
                                            }
                                        }
                                        catch (OperationCanceledException)
                                        {
                                            throw;
                                        }
                                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                                        {
                                            LogInaccessible(candidate.FilePath, ex);
                                            placed = true;
                                            break;
                                        }
                                    }

                                    if (!placed)
                                        subClusters.Add(new List<FileEntry> { candidate });
                                }

                                clusterResults[groupIdx] = subClusters.Where(c => c.Count >= 2).ToList();
                                int done = Interlocked.Increment(ref stage4Done);
                                ReportProgress(DuplicateScanStage.ByteVerifying, $"Etap 4/4: Weryfikacja bajt-po-bajcie {done:N0}/{candidateGroups.Count:N0}…", done, candidateGroups.Count);
                            }).ConfigureAwait(false);

                        foreach (var list in clusterResults)
                        {
                            if (list == null)
                                continue;
                            foreach (var cluster in list)
                                verifiedClusters.Add((cluster, true));
                        }
                    }
                    else
                    {
                        foreach (var group in candidateGroups)
                            verifiedClusters.Add((group, false));
                    }
                }

                AppLogger.Info($"[Duplikaty] Etap 4/4 zakończony ({stageSw.ElapsedMilliseconds}ms): zweryfikowaneGrupy={verifiedClusters.Count:N0}.");

                // Sortowanie końcowe grup (największe odzyskane miejsce na górze) oraz plików wewnątrz grupy
                var sortedClusters = verifiedClusters
                    .OrderByDescending(c => c.Entries[0].Length * (c.Entries.Count - 1L))
                    .ThenByDescending(c => c.Entries[0].Length)
                    .ThenBy(c => c.Entries.OrderBy(e => e.FilePath, StringComparer.OrdinalIgnoreCase).First().FilePath, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var finalGroups = new List<DuplicateGroup>(sortedClusters.Count);
                for (int i = 0; i < sortedClusters.Count; i++)
                {
                    int groupId = i + 1;
                    var (entries, byteVerified) = sortedClusters[i];

                    var orderedEntries = entries
                        .OrderBy(e => e.LastWriteTime)
                        .ThenBy(e => e.FilePath.Length)
                        .ThenBy(e => e.FilePath, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    long size = orderedEntries[0].Length;
                    string sizeFormatted = FormatFileSize(size);
                    string shaHex = orderedEntries[0].FullHashHex;
                    int copyCount = orderedEntries.Count;

                    var fileItems = orderedEntries.Select(e => new DuplicateFileItem
                    {
                        GroupId = groupId,
                        FilePath = e.FilePath,
                        FileName = Path.GetFileName(e.FilePath),
                        DirectoryPath = Path.GetDirectoryName(e.FilePath) ?? string.Empty,
                        FileSize = size,
                        FileSizeFormatted = sizeFormatted,
                        LastWriteTime = e.LastWriteTime,
                        Sha256Hex = shaHex,
                        ByteVerified = byteVerified,
                        GroupCopyCount = copyCount
                    }).ToList();

                    finalGroups.Add(new DuplicateGroup
                    {
                        GroupId = groupId,
                        FileSize = size,
                        Sha256Hex = shaHex,
                        ByteVerified = byteVerified,
                        Files = fileItems
                    });
                }

                ApplyKeepStrategy(finalGroups, DuplicateKeepStrategy.KeepOldest);

                sw.Stop();
                AppLogger.Info(
                    $"[Duplikaty] Koniec ({sw.Elapsed.TotalSeconds:F2}s): grupy={finalGroups.Count:N0}, " +
                    $"plikiWGrupach={finalGroups.Sum(g => g.Files.Count):N0}, doOdzyskania={FormatFileSize(finalGroups.Sum(g => g.ReclaimableBytes))}, " +
                    $"cacheHits={cachePartialHits + cacheFullHits:N0}, obliczone={computedPartial + computedFull:N0}.");

                ReportProgress(
                    DuplicateScanStage.Completed,
                    $"Zakończono w {sw.Elapsed:mm\\:ss}: znaleziono {finalGroups.Count:N0} grup duplikatów.",
                    1,
                    1,
                    force: true);

                return new DuplicateScanResult
                {
                    RootFolder = options.RootFolder,
                    TotalFilesScanned = totalFilesScanned,
                    SizeCandidateCount = sizeCandidateCount,
                    PartialHashCandidateCount = partialHashCandidateCount,
                    FullHashEvaluatedCount = fullHashEvaluated,
                    SkippedInaccessibleCount = skippedInaccessible,
                    CachePartialHits = cachePartialHits,
                    CacheFullHits = cacheFullHits,
                    ComputedPartialCount = computedPartial,
                    ComputedFullCount = computedFull,
                    CacheEntriesTotal = hashCache?.Count ?? 0,
                    Elapsed = sw.Elapsed,
                    Groups = finalGroups
                };
            }
            finally
            {
                SaveCacheCheckpoint("końcowy");
            }
        }, cancellationToken);
    }

    private static async Task<string> ComputePartialSha256Async(string filePath, long fileLength, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PartialChunkSize);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> lengthBytes = stackalloc byte[sizeof(long)];
            BitConverter.TryWriteBytes(lengthBytes, fileLength);
            hasher.AppendData(lengthBytes);

            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                PartialChunkSize,
                FileOptions.RandomAccess | FileOptions.Asynchronous);

            long middleOffset = Math.Max(0, (fileLength - PartialChunkSize) / 2);
            long tailOffset = Math.Max(0, fileLength - PartialChunkSize);

            long[] offsets = middleOffset > 0 && tailOffset > middleOffset
                ? new[] { 0L, middleOffset, tailOffset }
                : tailOffset > 0
                    ? new[] { 0L, tailOffset }
                    : new[] { 0L };

            foreach (long offset in offsets)
            {
                ct.ThrowIfCancellationRequested();
                fs.Position = offset;
                int read = await ReadUpToAsync(fs, buffer.AsMemory(0, PartialChunkSize), ct).ConfigureAwait(false);
                if (read > 0)
                    hasher.AppendData(buffer.AsSpan(0, read));
            }

            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<string> ComputeFullSha256Async(string filePath, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                StreamBufferSize,
                FileOptions.SequentialScan | FileOptions.Asynchronous);

            int read;
            while ((read = await fs.ReadAsync(buffer.AsMemory(0, StreamBufferSize), ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer.AsSpan(0, read));
            }

            return Convert.ToHexString(hasher.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<bool> AreFilesByteIdenticalAsync(string pathA, string pathB, CancellationToken ct)
    {
        if (string.Equals(pathA, pathB, StringComparison.OrdinalIgnoreCase))
            return true;

        byte[] bufA = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        byte[] bufB = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            await using var fsA = new FileStream(
                pathA,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                StreamBufferSize,
                FileOptions.SequentialScan | FileOptions.Asynchronous);
            await using var fsB = new FileStream(
                pathB,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                StreamBufferSize,
                FileOptions.SequentialScan | FileOptions.Asynchronous);

            if (fsA.Length != fsB.Length)
                return false;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int readA = await ReadUpToAsync(fsA, bufA.AsMemory(0, StreamBufferSize), ct).ConfigureAwait(false);
                int readB = await ReadUpToAsync(fsB, bufB.AsMemory(0, StreamBufferSize), ct).ConfigureAwait(false);

                if (readA != readB)
                    return false;
                if (readA == 0)
                    return true;

                if (!bufA.AsSpan(0, readA).SequenceEqual(bufB.AsSpan(0, readB)))
                    return false;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bufA);
            ArrayPool<byte>.Shared.Return(bufB);
        }
    }

    private static async Task<int> ReadUpToAsync(FileStream fs, Memory<byte> target, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < target.Length)
        {
            int read = await fs.ReadAsync(target[totalRead..], ct).ConfigureAwait(false);
            if (read == 0)
                break;
            totalRead += read;
        }
        return totalRead;
    }

    /// <summary>
    /// Automatycznie oznacza duplikaty w każdej grupie tak, aby dokładnie jeden wybrany plik pozostał nietknięty.
    /// </summary>
    public static void ApplyKeepStrategy(IEnumerable<DuplicateGroup> groups, DuplicateKeepStrategy strategy)
    {
        foreach (var group in groups)
        {
            if (group.Files.Count == 0)
                continue;

            DuplicateFileItem keeper = strategy == DuplicateKeepStrategy.KeepShortestPath
                ? group.Files
                    .OrderBy(f => f.FilePath.Length)
                    .ThenBy(f => f.LastWriteTime)
                    .ThenBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
                    .First()
                : group.Files
                    .OrderBy(f => f.LastWriteTime)
                    .ThenBy(f => f.FilePath.Length)
                    .ThenBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
                    .First();

            foreach (var file in group.Files)
            {
                file.IsMarkedForDeletion = !ReferenceEquals(file, keeper);
            }
        }
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024)
            return $"{bytes} B";
        if (bytes < 1024L * 1024)
            return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):F2} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public static void ExportGroupsToCsv(string outputPath, IEnumerable<DuplicateGroup> groups)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Grupa;Rola;NazwaPliku;Folder;PelnaSciezka;RozmiarB;DataModyfikacji;SHA256;ZweryfikowanoBajtPoBajcie");

        foreach (var group in groups)
        {
            foreach (var item in group.Files)
            {
                string role = item.IsMarkedForDeletion ? "Do usuniecia" : "Zachowaj";
                sb.AppendLine(string.Join(";",
                    item.GroupId.ToString(CultureInfo.InvariantCulture),
                    EscapeCsv(role),
                    EscapeCsv(item.FileName),
                    EscapeCsv(item.DirectoryPath),
                    EscapeCsv(item.FilePath),
                    item.FileSize.ToString(CultureInfo.InvariantCulture),
                    EscapeCsv(item.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                    EscapeCsv(item.Sha256Hex),
                    item.ByteVerified ? "TAK" : "NIE"));
            }
        }

        File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        if (value.Contains(';') || value.Contains('"') || value.Contains('\n') || value.Contains('\r'))
            return "\"" + value.Replace("\"", "\"\"") + "\"";

        return value;
    }

    /// <summary>
    /// Bezpieczne przeniesienie pliku do Kosza Windows poprzez Shell API (bez trwałego kasowania).
    /// </summary>
    public static bool MoveFileToRecycleBin(string filePath, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            error = "Plik nie istnieje na dysku.";
            return false;
        }

        try
        {
            var shFileOp = new SHFILEOPSTRUCTW
            {
                hwnd = IntPtr.Zero,
                wFunc = FO_DELETE,
                pFrom = filePath + "\0\0",
                pTo = null,
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
                fAnyOperationsAborted = false,
                hNameMappings = IntPtr.Zero,
                lpszProgressTitle = null
            };

            int result = SHFileOperationW(ref shFileOp);
            if (result != 0 || shFileOp.fAnyOperationsAborted)
            {
                error = $"Błąd operacji Kosza Windows (kod 0x{result:X}).";
                return false;
            }

            return !File.Exists(filePath);
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pFrom;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);
}
