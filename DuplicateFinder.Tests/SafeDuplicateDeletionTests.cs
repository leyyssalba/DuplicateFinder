using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using DuplicateFinder.Models;
using DuplicateFinder.Services;
using Xunit;

namespace DuplicateFinder.Tests;

public sealed class SafeDuplicateDeletionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "DuplicateFinder_SafeDeleteTests_" + Guid.NewGuid().ToString("N"));

    public SafeDuplicateDeletionTests() => Directory.CreateDirectory(_root);

    private (DuplicateFileItem Target, DuplicateFileItem Keeper) CreatePair()
    {
        var bytes = Encoding.UTF8.GetBytes("SafeDuplicateDeletion test " + Guid.NewGuid());
        var first = Path.Combine(_root, "target.bin");
        var second = Path.Combine(_root, "keeper.bin");
        File.WriteAllBytes(first, bytes);
        File.WriteAllBytes(second, bytes);
        return (Snapshot(first), Snapshot(second));
    }

    private static DuplicateFileItem Snapshot(string path)
    {
        var info = new FileInfo(path);
        return new DuplicateFileItem
        {
            FilePath = path,
            FileName = info.Name,
            DirectoryPath = info.DirectoryName ?? "",
            FileSize = info.Length,
            LastWriteTime = info.LastWriteTime,
            Sha256Hex = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
        };
    }

    [Fact]
    public void ValidDuplicate_PermanentMode_DeletesOnlyTarget()
    {
        var (target, keeper) = CreatePair();
        var ok = SafeDuplicateDeletion.TryDelete(target, keeper, true, CancellationToken.None, out var error);
        Assert.True(ok, error);
        Assert.False(File.Exists(target.FilePath));
        Assert.True(File.Exists(keeper.FilePath));
    }

    [Fact]
    public void SameFileAsKeeper_IsRejected()
    {
        var (target, _) = CreatePair();
        var ok = SafeDuplicateDeletion.TryDelete(target, target, true, CancellationToken.None, out var error);
        Assert.False(ok);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.True(File.Exists(target.FilePath));
    }

    [Fact]
    public void MissingKeeper_IsRejected()
    {
        var (target, keeper) = CreatePair();
        File.Delete(keeper.FilePath);
        Assert.False(SafeDuplicateDeletion.TryDelete(target, keeper, true, CancellationToken.None, out _));
        Assert.True(File.Exists(target.FilePath));
    }

    [Fact]
    public void ChangedTargetContentWithSameLength_IsRejected()
    {
        var (target, keeper) = CreatePair();
        var original = File.ReadAllBytes(target.FilePath);
        original[0] ^= 0x40;
        File.WriteAllBytes(target.FilePath, original);
        File.SetLastWriteTime(target.FilePath, target.LastWriteTime);
        Assert.False(SafeDuplicateDeletion.TryDelete(target, keeper, true, CancellationToken.None, out _));
        Assert.True(File.Exists(target.FilePath));
        Assert.True(File.Exists(keeper.FilePath));
    }

    [Fact]
    public void ChangedKeeperContent_IsRejected()
    {
        var (target, keeper) = CreatePair();
        var original = File.ReadAllBytes(keeper.FilePath);
        original[0] ^= 0x40;
        File.WriteAllBytes(keeper.FilePath, original);
        File.SetLastWriteTime(keeper.FilePath, keeper.LastWriteTime);
        Assert.False(SafeDuplicateDeletion.TryDelete(target, keeper, true, CancellationToken.None, out _));
        Assert.True(File.Exists(target.FilePath));
    }

    [Fact]
    public void ChangedFileSize_IsRejected()
    {
        var (target, keeper) = CreatePair();
        File.AppendAllText(target.FilePath, "extra");
        Assert.False(SafeDuplicateDeletion.TryDelete(target, keeper, true, CancellationToken.None, out _));
        Assert.True(File.Exists(target.FilePath));
    }

    [Fact]
    public void WrongRecordedHash_IsRejected()
    {
        var (target, keeper) = CreatePair();
        var badTarget = new DuplicateFileItem
        {
            FilePath = target.FilePath,
            FileSize = target.FileSize,
            LastWriteTime = target.LastWriteTime,
            Sha256Hex = new string('0', 64)
        };
        Assert.False(SafeDuplicateDeletion.TryDelete(badTarget, keeper, true, CancellationToken.None, out _));
        Assert.True(File.Exists(target.FilePath));
    }

    [Fact]
    public void CancelledToken_DoesNotDelete()
    {
        var (target, keeper) = CreatePair();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.False(SafeDuplicateDeletion.TryDelete(target, keeper, true, cts.Token, out _));
        Assert.True(File.Exists(target.FilePath));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
