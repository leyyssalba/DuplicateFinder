using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using DuplicateFinder.Models;

namespace DuplicateFinder.Services;

/// <summary>Fail-closed deletion guard, shared by both deletion modes.</summary>
public static class SafeDuplicateDeletion
{
    public static bool TryDelete(DuplicateFileItem target, DuplicateFileItem keeper,
        bool permanent, CancellationToken cancellationToken, out string? error)
    {
        error = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string targetPath = Path.GetFullPath(target.FilePath);
            string keeperPath = Path.GetFullPath(keeper.FilePath);
            if (string.Equals(targetPath, keeperPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Kopia do zachowania jest tym samym plikiem.");
            var t = new FileInfo(targetPath);
            var k = new FileInfo(keeperPath);
            t.Refresh(); k.Refresh();
            if (!t.Exists || !k.Exists) throw new IOException("Brak pliku lub kopii do zachowania.");
            if ((t.Attributes & FileAttributes.ReparsePoint) != 0 || (k.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linki symboliczne i punkty ponownej analizy nie są usuwane.");
            if (t.Length != target.FileSize || k.Length != keeper.FileSize || t.Length != k.Length ||
                t.LastWriteTimeUtc != target.LastWriteTime.ToUniversalTime() ||
                k.LastWriteTimeUtc != keeper.LastWriteTime.ToUniversalTime())
                throw new IOException("Rozmiar lub data modyfikacji zmieniły się od skanowania.");
            if (string.IsNullOrWhiteSpace(target.Sha256Hex) ||
                !string.Equals(target.Sha256Hex, keeper.Sha256Hex, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Brak zgodnego SHA-256 ze skanowania.");
            cancellationToken.ThrowIfCancellationRequested();
            // Fresh SHA-256, not the cache. FileShare.None prevents ordinary concurrent writers
            // during verification; locks are released before the shell recycle operation.
            string targetHash = HashFile(targetPath, cancellationToken);
            string keeperHash = HashFile(keeperPath, cancellationToken);
            if (!string.Equals(targetHash, target.Sha256Hex, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(keeperHash, targetHash, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Zawartość nie zgadza się ze skanowaniem.");
            cancellationToken.ThrowIfCancellationRequested();
            t.Refresh(); k.Refresh();
            if (!t.Exists || !k.Exists || t.Length != target.FileSize || k.Length != keeper.FileSize ||
                t.LastWriteTimeUtc != target.LastWriteTime.ToUniversalTime() ||
                k.LastWriteTimeUtc != keeper.LastWriteTime.ToUniversalTime())
                throw new IOException("Plik zmienił się podczas weryfikacji.");
            if (permanent)
            {
                File.Delete(targetPath);
                if (File.Exists(targetPath)) throw new IOException("Plik nadal istnieje po usunięciu.");
                return true;
            }
            return DuplicateFinderService.MoveFileToRecycleBin(targetPath, out error);
        }
        catch (OperationCanceledException) { error = "Anulowano"; return false; }
        catch (Exception ex) { error = ex.Message; return false; }
    }

    private static string HashFile(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
        using var sha = SHA256.Create();
        byte[] buffer = new byte[128 * 1024];
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            sha.TransformBlock(buffer, 0, n, buffer, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }
}
