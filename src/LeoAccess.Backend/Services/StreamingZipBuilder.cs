using System.IO.Compression;

namespace LeoAccess.Backend.Services;

/// <summary>
/// Builds release ZIPs on a temporary file with a bounded streaming copy. Unlike the old
/// MemoryStream + ToArray pattern, peak memory stays at one copy buffer regardless of how
/// large the payload is. Each call uses a unique temp file, so concurrent downloads cannot
/// share or corrupt state.
/// </summary>
public static class StreamingZipBuilder
{
    public static string CreateTempZip(
        IEnumerable<PackageFileEntry> entries,
        CancellationToken cancellationToken,
        long maxTotalBytes = 1_500_000_000)
    {
        var tempPath = Path.Combine(
            Path.GetTempPath(),
            $"leoaccess-package-{Guid.NewGuid():N}.zip");

        try
        {
            long total = 0;
            using (var file = new FileStream(
                tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 1 << 16, FileOptions.SequentialScan))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!File.Exists(entry.SourcePath))
                        continue;

                    var info = new FileInfo(entry.SourcePath);
                    total += info.Length;
                    if (total > maxTotalBytes)
                        throw new InvalidOperationException(
                            $"Package payload exceeds the {maxTotalBytes / (1024 * 1024)} MB limit.");

                    var zipEntry = archive.CreateEntry(entry.EntryName, CompressionLevel.Optimal);
                    using var destination = zipEntry.Open();
                    using var source = new FileStream(
                        entry.SourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                        bufferSize: 1 << 16, FileOptions.SequentialScan);
                    source.CopyTo(destination, 1 << 16);
                }
            }

            return tempPath;
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    public static FileStream OpenForResponse(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 1 << 16, FileOptions.SequentialScan | FileOptions.DeleteOnClose);

    public static void TryDelete(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup; DeleteOnClose handles the normal response path.
        }
    }
}

public sealed record PackageFileEntry(string SourcePath, string EntryName);
