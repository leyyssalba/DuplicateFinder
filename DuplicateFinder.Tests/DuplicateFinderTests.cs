using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DuplicateFinder.Models;
using DuplicateFinder.Services;
using Xunit;

namespace DuplicateFinder.Tests;

public class DuplicateFinderTests : IDisposable
{
    private readonly string _tempRoot;

    public DuplicateFinderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DuplicateFinder_DupTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignoruj ewentualne blokady plików tymczasowych przy sprzątaniu
        }
    }

    private static byte[] CreateDeterministicBytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Fact]
    public async Task IdenticalContentDifferentNamesAndSubdirs_DetectedAsSingleDuplicateGroup()
    {
        byte[] content = CreateDeterministicBytes(180_000, seed: 42);
        string expectedSha = Convert.ToHexString(SHA256.HashData(content));

        string subA = Path.Combine(_tempRoot, "FolderA");
        string subB = Path.Combine(_tempRoot, "FolderB", "Deep");
        Directory.CreateDirectory(subA);
        Directory.CreateDirectory(subB);

        string file1 = Path.Combine(_tempRoot, "original.mp3");
        string file2 = Path.Combine(subA, "copy_renamed.flac");
        string file3 = Path.Combine(subB, "backup.bin");
        string unique = Path.Combine(_tempRoot, "unique.mp3");

        await File.WriteAllBytesAsync(file1, content);
        await File.WriteAllBytesAsync(file2, content);
        await File.WriteAllBytesAsync(file3, content);
        await File.WriteAllBytesAsync(unique, CreateDeterministicBytes(180_000, seed: 99));

        File.SetLastWriteTimeUtc(file1, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(file2, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(file3, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var service = new DuplicateFinderService();
        var result = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            IncludeSubdirectories = true,
            OnlyAudioFiles = false,
            VerifyByteByByte = true,
            MaxDegreeOfParallelism = 4
        });

        Assert.Equal(4, result.TotalFilesScanned);
        var group = Assert.Single(result.Groups);
        Assert.True(group.ByteVerified);
        Assert.Equal(expectedSha, group.Sha256Hex);
        Assert.Equal(3, group.Files.Count);
        Assert.Equal(180_000L * 2, result.TotalReclaimableBytes);

        // Najstarszy plik powinien pozostać niezaznaczony do usunięcia
        Assert.False(group.Files[0].IsMarkedForDeletion);
        Assert.Equal(file1, group.Files[0].FilePath);
        Assert.True(group.Files[1].IsMarkedForDeletion);
        Assert.True(group.Files[2].IsMarkedForDeletion);
    }

    [Fact]
    public async Task SameSizeFilesDifferingByOneByteOutsidePartialSample_NotReportedAsDuplicates()
    {
        // Plik 200 KB: identyczne próbki na początku (0..16 KB), środku (~92..108 KB) i końcu (184..200 KB),
        // różni się o 1 bajt na offsecie 40 KB (wymusza kolizję w etapie 2 -> odrzucenie w etapie 3).
        byte[] bytesA = CreateDeterministicBytes(200_000, seed: 777);
        byte[] bytesB = (byte[])bytesA.Clone();
        bytesB[40_000] ^= 0xFF;

        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "track_a.mp3"), bytesA);
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "track_b.mp3"), bytesB);

        var service = new DuplicateFinderService();
        var result = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            VerifyByteByByte = true,
            MaxDegreeOfParallelism = 4
        });

        Assert.Equal(2, result.SizeCandidateCount);
        Assert.Equal(2, result.PartialHashCandidateCount);
        Assert.Empty(result.Groups);
    }

    [Fact]
    public async Task SameSizeSmallFiles_Under64KB_OneByteDiff_NotReportedAsDuplicates()
    {
        byte[] smallA = CreateDeterministicBytes(16_384, seed: 10);
        byte[] smallB = (byte[])smallA.Clone();
        smallB[8_000] ^= 0x01;

        byte[] smallDup = (byte[])smallA.Clone();

        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "s1.mp3"), smallA);
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "s2_diff.mp3"), smallB);
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "s3_dup.mp3"), smallDup);

        var service = new DuplicateFinderService();
        var result = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            VerifyByteByByte = true
        });

        var group = Assert.Single(result.Groups);
        Assert.Equal(2, group.Files.Count);
        Assert.Contains(group.Files, f => f.FileName == "s1.mp3");
        Assert.Contains(group.Files, f => f.FileName == "s3_dup.mp3");
    }

    [Fact]
    public async Task LargeBatchMultiThreaded_DeterministicExactGroups()
    {
        // Tworzy 250 plików w zagnieżdżonych folderach: 3 grupy duplikatów (5 + 3 + 2 = 10 plików -> 7 nadmiarowych) + 240 unikalnych
        byte[] payload5 = CreateDeterministicBytes(80_000, seed: 1001);
        byte[] payload3 = CreateDeterministicBytes(95_000, seed: 1002);
        byte[] payload2 = CreateDeterministicBytes(12_000, seed: 1003);

        for (int dirIdx = 0; dirIdx < 5; dirIdx++)
            Directory.CreateDirectory(Path.Combine(_tempRoot, $"dir_{dirIdx}"));

        for (int i = 0; i < 5; i++)
            await File.WriteAllBytesAsync(Path.Combine(_tempRoot, $"dir_{i}", $"dup5_{i}.mp3"), payload5);

        for (int i = 0; i < 3; i++)
            await File.WriteAllBytesAsync(Path.Combine(_tempRoot, $"dir_{i}", $"dup3_{i}.mp3"), payload3);

        for (int i = 0; i < 2; i++)
            await File.WriteAllBytesAsync(Path.Combine(_tempRoot, $"dir_{i}", $"dup2_{i}.wav"), payload2);

        for (int i = 0; i < 240; i++)
        {
            int len = 10_000 + (i % 15) * 100;
            await File.WriteAllBytesAsync(
                Path.Combine(_tempRoot, $"dir_{i % 5}", $"unique_{i:D3}.mp3"),
                CreateDeterministicBytes(len, seed: 2000 + i));
        }

        var service = new DuplicateFinderService();
        var result = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            IncludeSubdirectories = true,
            VerifyByteByByte = true,
            MaxDegreeOfParallelism = 4
        });

        Assert.Equal(250, result.TotalFilesScanned);
        Assert.Equal(3, result.Groups.Count);
        Assert.Equal(7, result.RedundantFileCount);
        Assert.Equal(80_000L * 4 + 95_000L * 2 + 12_000L * 1, result.TotalReclaimableBytes);
    }

    [Fact]
    public async Task Filters_OnlyAudioFiles_IncludeSubdirectories_SkipEmptyFiles()
    {
        byte[] content = CreateDeterministicBytes(4_096, seed: 55);
        string sub = Path.Combine(_tempRoot, "Sub");
        Directory.CreateDirectory(sub);

        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "a.mp3"), content);
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "b.txt"), content);
        await File.WriteAllBytesAsync(Path.Combine(sub, "c.mp3"), content);
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "empty1.mp3"), Array.Empty<byte>());
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "empty2.mp3"), Array.Empty<byte>());

        var service = new DuplicateFinderService();

        // Tylko pliki audio z podkatalogami (bez pustych): a.mp3 + c.mp3 -> 1 grupa
        var audioOnly = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            IncludeSubdirectories = true,
            OnlyAudioFiles = true,
            SkipEmptyFiles = true
        });
        var audioGroup = Assert.Single(audioOnly.Groups);
        Assert.Equal(2, audioGroup.Files.Count);

        // Bez podkatalogów + wszystkie pliki: a.mp3 + b.txt -> 1 grupa, bez c.mp3
        var topOnly = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            IncludeSubdirectories = false,
            OnlyAudioFiles = false,
            SkipEmptyFiles = true
        });
        var topGroup = Assert.Single(topOnly.Groups);
        Assert.DoesNotContain(topGroup.Files, f => f.FileName == "c.mp3");

        // Z włączonymi pustymi plikami (SkipEmptyFiles = false) -> pojawia się osobna grupa 0 B
        var withEmpty = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            IncludeSubdirectories = true,
            OnlyAudioFiles = true,
            SkipEmptyFiles = false
        });
        Assert.Equal(2, withEmpty.Groups.Count);
    }

    [Fact]
    public void KeepStrategies_AlwaysRetainExactlyOneFilePerGroup()
    {
        var olderLongerPath = new DuplicateFileItem
        {
            GroupId = 1,
            FilePath = @"C:\Music\Archive\Subfolder\Deep\song_old.mp3",
            LastWriteTime = new DateTime(2020, 1, 1)
        };
        var newerShorterPath = new DuplicateFileItem
        {
            GroupId = 1,
            FilePath = @"C:\a.mp3",
            LastWriteTime = new DateTime(2025, 5, 1)
        };
        var group = new DuplicateGroup
        {
            GroupId = 1,
            FileSize = 1000,
            Files = { olderLongerPath, newerShorterPath }
        };

        DuplicateFinderService.ApplyKeepStrategy(new[] { group }, DuplicateKeepStrategy.KeepOldest);
        Assert.False(olderLongerPath.IsMarkedForDeletion);
        Assert.True(newerShorterPath.IsMarkedForDeletion);

        DuplicateFinderService.ApplyKeepStrategy(new[] { group }, DuplicateKeepStrategy.KeepShortestPath);
        Assert.True(olderLongerPath.IsMarkedForDeletion);
        Assert.False(newerShorterPath.IsMarkedForDeletion);
    }

    [Fact]
    public async Task CancellationToken_CancelsCleanly()
    {
        await File.WriteAllBytesAsync(Path.Combine(_tempRoot, "f.mp3"), CreateDeterministicBytes(1024, seed: 1));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var service = new DuplicateFinderService();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.FindDuplicatesAsync(new DuplicateScanOptions { RootFolder = _tempRoot }, cancellationToken: cts.Token));
    }

    [Fact]
    public void ExportGroupsToCsv_WritesValidUtf8BomCsv()
    {
        string csvPath = Path.Combine(_tempRoot, "dups.csv");
        var groups = new[]
        {
            new DuplicateGroup
            {
                GroupId = 1,
                FileSize = 2048,
                Sha256Hex = "ABCDEF1234567890",
                ByteVerified = true,
                Files =
                {
                    new DuplicateFileItem
                    {
                        GroupId = 1,
                        FileName = "track;1.mp3",
                        DirectoryPath = @"C:\Music",
                        FilePath = @"C:\Music\track;1.mp3",
                        FileSize = 2048,
                        LastWriteTime = new DateTime(2026, 1, 2, 3, 4, 5),
                        Sha256Hex = "ABCDEF1234567890",
                        ByteVerified = true,
                        IsMarkedForDeletion = false
                    }
                }
            }
        };

        DuplicateFinderService.ExportGroupsToCsv(csvPath, groups);
        byte[] raw = File.ReadAllBytes(csvPath);
        Assert.True(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);

        string text = File.ReadAllText(csvPath, Encoding.UTF8);
        Assert.Contains("Grupa;Rola;NazwaPliku;", text);
        Assert.Contains("\"track;1.mp3\"", text);
        Assert.Contains("Zachowaj", text);
    }

    [Fact]
    public async Task HashCache_SecondScanUsesCachedHashes_AndInvalidatesOnFileModification()
    {
        string cacheFile = Path.Combine(_tempRoot, "cache", "test_dup_cache.json.gz");
        byte[] content = CreateDeterministicBytes(140_000, seed: 808);
        string fileA = Path.Combine(_tempRoot, "a_cache.mp3");
        string fileB = Path.Combine(_tempRoot, "b_cache.mp3");

        await File.WriteAllBytesAsync(fileA, content);
        await File.WriteAllBytesAsync(fileB, content);
        File.SetLastWriteTimeUtc(fileA, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(fileB, new DateTime(2025, 1, 1, 0, 0, 1, DateTimeKind.Utc));

        var service = new DuplicateFinderService();

        // Skan 1: zimny cache -> liczy hashe częściowe i pełne
        var scan1 = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            UseHashCache = true,
            CustomCachePath = cacheFile,
            VerifyByteByByte = true
        });

        Assert.Single(scan1.Groups);
        Assert.Equal(2, scan1.ComputedPartialCount);
        Assert.Equal(0, scan1.CachePartialHits);
        Assert.True(File.Exists(cacheFile));

        // Skan 2: ten sam zestaw plików -> trafienia z cache, 0 nowych obliczeń SHA-256
        var scan2 = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            UseHashCache = true,
            CustomCachePath = cacheFile,
            VerifyByteByByte = true
        });

        Assert.Single(scan2.Groups);
        Assert.Equal(2, scan2.CachePartialHits);
        Assert.Equal(0, scan2.ComputedPartialCount);
        Assert.Equal(0, scan2.ComputedFullCount);

        // Skan 3: modyfikacja 1 bajtu + aktualizacja czasu modyfikacji -> unieważnienie cache i wykrycie różnicy
        byte[] modified = (byte[])content.Clone();
        modified[50_000] ^= 0xAA;
        await File.WriteAllBytesAsync(fileB, modified);
        File.SetLastWriteTimeUtc(fileB, new DateTime(2026, 2, 2, 0, 0, 0, DateTimeKind.Utc));

        var scan3 = await service.FindDuplicatesAsync(new DuplicateScanOptions
        {
            RootFolder = _tempRoot,
            UseHashCache = true,
            CustomCachePath = cacheFile,
            VerifyByteByByte = true
        });

        Assert.Empty(scan3.Groups);
        Assert.Equal(1, scan3.CachePartialHits);
        Assert.Equal(1, scan3.ComputedPartialCount);
    }

    [Fact]
    public void HashCache_ClearRemovesDiskFileAndEntries()
    {
        string cacheFile = Path.Combine(_tempRoot, "clear_cache.json.gz");
        var cache = DuplicateHashCache.LoadOrCreate(cacheFile);
        cache.SetFullHash(Path.Combine(_tempRoot, "x.mp3"), 1234, 99999, "PARTIAL", "FULL");
        cache.Save();

        Assert.Equal(1, cache.Count);
        Assert.True(File.Exists(cacheFile));

        cache.Clear();

        Assert.Equal(0, cache.Count);
        Assert.False(File.Exists(cacheFile));
    }
}
