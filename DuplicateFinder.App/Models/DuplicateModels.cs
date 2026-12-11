using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace DuplicateFinder.Models;

public enum DuplicateScanStage
{
    Enumerating,
    PartialHashing,
    FullHashing,
    ByteVerifying,
    Completed
}

public enum DuplicateKeepStrategy
{
    KeepOldest,
    KeepShortestPath
}

public sealed class DuplicateScanOptions
{
    public string RootFolder { get; init; } = string.Empty;
    public bool IncludeSubdirectories { get; init; } = true;
    public bool OnlyAudioFiles { get; init; } = false;
    public bool SkipEmptyFiles { get; init; } = true;
    public bool VerifyByteByByte { get; init; } = true;
    public bool UseHashCache { get; init; } = true;
    public string? CustomCachePath { get; init; }
    public int MaxDegreeOfParallelism { get; init; } = Math.Clamp(Environment.ProcessorCount, 2, 8);
}

public sealed class DuplicateScanProgress
{
    public DuplicateScanStage Stage { get; init; }
    public string StageDescription { get; init; } = string.Empty;
    public int ProcessedCount { get; init; }
    public int TotalCount { get; init; }
    public long TotalFilesScanned { get; init; }
    public double Percent => TotalCount > 0 ? Math.Min(100.0, ProcessedCount * 100.0 / TotalCount) : 0.0;
}

public sealed class DuplicateFileItem : INotifyPropertyChanged
{
    private bool _isMarkedForDeletion;
    private int _groupCopyCount;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int GroupId { get; init; }
    public string FilePath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public string DirectoryPath { get; init; } = string.Empty;
    public long FileSize { get; init; }
    public string FileSizeFormatted { get; init; } = string.Empty;
    public DateTime LastWriteTime { get; init; }
    public string Sha256Hex { get; init; } = string.Empty;
    public string Sha256Short => Sha256Hex.Length >= 12 ? Sha256Hex[..12] : Sha256Hex;
    public bool ByteVerified { get; init; }

    public int GroupCopyCount
    {
        get => _groupCopyCount;
        set
        {
            if (_groupCopyCount != value)
            {
                _groupCopyCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(GroupHeader));
                OnPropertyChanged(nameof(GroupLabel));
            }
        }
    }

    public string GroupHeader => $"Grupa #{GroupId}  •  {GroupCopyCount} pliki  •  {FileSizeFormatted}  •  SHA-256: {Sha256Short}…";
    public string GroupLabel => $"#{GroupId} ({GroupCopyCount}x)";
    public bool IsAlternateGroup => (GroupId % 2) == 0;

    public bool IsMarkedForDeletion
    {
        get => _isMarkedForDeletion;
        set
        {
            if (_isMarkedForDeletion != value)
            {
                _isMarkedForDeletion = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(RoleLabel));
            }
        }
    }

    public string RoleLabel => IsMarkedForDeletion ? "🗑 Do usunięcia" : "✅ Zachowaj";

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class DuplicateGroup
{
    public int GroupId { get; init; }
    public long FileSize { get; init; }
    public string Sha256Hex { get; init; } = string.Empty;
    public bool ByteVerified { get; init; }
    public List<DuplicateFileItem> Files { get; init; } = new();
    public long ReclaimableBytes => Files.Count > 1 ? FileSize * (Files.Count - 1) : 0;
}

public sealed class DuplicateScanResult
{
    public string RootFolder { get; init; } = string.Empty;
    public long TotalFilesScanned { get; init; }
    public long SizeCandidateCount { get; init; }
    public long PartialHashCandidateCount { get; init; }
    public long FullHashEvaluatedCount { get; init; }
    public long SkippedInaccessibleCount { get; init; }
    public long CachePartialHits { get; init; }
    public long CacheFullHits { get; init; }
    public long ComputedPartialCount { get; init; }
    public long ComputedFullCount { get; init; }
    public int CacheEntriesTotal { get; init; }
    public TimeSpan Elapsed { get; init; }
    public List<DuplicateGroup> Groups { get; init; } = new();
    public int TotalDuplicateFiles => Groups.Sum(g => g.Files.Count);
    public int RedundantFileCount => Groups.Sum(g => Math.Max(0, g.Files.Count - 1));
    public long TotalReclaimableBytes => Groups.Sum(g => g.ReclaimableBytes);
}
