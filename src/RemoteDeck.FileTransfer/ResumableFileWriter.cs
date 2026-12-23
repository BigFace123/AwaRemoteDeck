using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteDeck.FileTransfer;

public enum ConflictAction {
    Overwrite,
    Skip,
    Rename,
    Resume
}

public sealed record PartMetadata(
    string TransferId,
    long FileSize,
    string Sha256Hex,
    long BytesWritten);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(PartMetadata))]
public partial class FileTransferJsonContext : JsonSerializerContext;

public static class FileTransferCompression {
    private static readonly HashSet<string> AlreadyCompressedExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz", ".zst",
        ".mp4", ".mkv", ".avi", ".mov", ".webm", ".mp3", ".aac", ".flac", ".ogg",
        ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".avif", ".pdf"
    };

    private static readonly HashSet<string> TextCompressibleExtensions = new(StringComparer.OrdinalIgnoreCase) {
        ".txt", ".log", ".json", ".xml", ".csv", ".md", ".yaml", ".yml",
        ".cs", ".js", ".ts", ".html", ".css", ".sql", ".ini", ".conf"
    };

    public static bool ShouldCompress(string fileName) {
        string ext = Path.GetExtension(fileName);
        if (AlreadyCompressedExtensions.Contains(ext)) {
            return false;
        }

        return TextCompressibleExtensions.Contains(ext);
    }
}

public sealed class ResumableFileWriter : IAsyncDisposable {
    private readonly string _finalPath;
    private readonly string _partPath;
    private readonly string _metaPath;
    private readonly PartMetadata _meta;
    private Microsoft.Win32.SafeHandles.SafeFileHandle? _handle;
    private long _currentOffset;

    public string FinalPath => _finalPath;
    public string PartPath => _partPath;
    public long CurrentOffset => Interlocked.Read(ref _currentOffset);

    private ResumableFileWriter(string finalPath, string partPath, string metaPath, PartMetadata meta, long startOffset) {
        _finalPath = finalPath;
        _partPath = partPath;
        _metaPath = metaPath;
        _meta = meta;
        _currentOffset = startOffset;
    }

    public static bool CanResume(string targetFinalPath, string transferId, long fileSize, string sha256Hex, out long resumeOffset) {
        resumeOffset = 0;
        string partPath = targetFinalPath + ".part";
        string metaPath = partPath + ".meta.json";

        if (!File.Exists(partPath) || !File.Exists(metaPath)) {
            return false;
        }

        try {
            byte[] metaBytes = File.ReadAllBytes(metaPath);
            var meta = JsonSerializer.Deserialize(metaBytes, FileTransferJsonContext.Default.PartMetadata);
            if (meta is null) {
                return false;
            }

            if (!string.Equals(meta.TransferId, transferId, StringComparison.Ordinal) ||
                meta.FileSize != fileSize ||
                !string.Equals(meta.Sha256Hex, sha256Hex, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }

            long actualLength = new FileInfo(partPath).Length;
            if (actualLength < 0 || actualLength > fileSize) {
                return false;
            }

            resumeOffset = actualLength;
            return true;
        } catch {
            return false;
        }
    }

    public static ResumableFileWriter Open(
        string targetFinalPath,
        string transferId,
        long fileSize,
        string sha256Hex,
        ConflictAction action,
        out long startOffset) {

        string resolvedFinal = action == ConflictAction.Rename
            ? SafePathValidator.GenerateUniquePath(targetFinalPath)
            : targetFinalPath;

        string? dir = Path.GetDirectoryName(resolvedFinal);
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }

        string partPath = resolvedFinal + ".part";
        string metaPath = partPath + ".meta.json";

        startOffset = 0;
        bool isResume = false;
        if (action == ConflictAction.Resume) {
            if (CanResume(resolvedFinal, transferId, fileSize, sha256Hex, out long offset)) {
                startOffset = offset;
                isResume = true;
            } else {
                // Source file changed or metadata mismatch -> reject silent resume.
                throw new InvalidOperationException("源文件已变更或校验信息不匹配，无法断点续传。");
            }
        }

        var handle = File.OpenHandle(
            partPath,
            isResume ? FileMode.OpenOrCreate : FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            FileOptions.Asynchronous | FileOptions.RandomAccess);

        var meta = new PartMetadata(transferId, fileSize, sha256Hex, startOffset);
        var writer = new ResumableFileWriter(resolvedFinal, partPath, metaPath, meta, startOffset) {
            _handle = handle
        };
        writer.PersistMeta(startOffset);
        return writer;
    }

    public async Task WriteChunkAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken ct = default) {
        if (_handle is null) {
            throw new ObjectDisposedException(nameof(ResumableFileWriter));
        }

        await RandomAccess.WriteAsync(_handle, data, offset, ct);
        long end = offset + data.Length;
        if (end > _currentOffset) {
            Interlocked.Exchange(ref _currentOffset, end);
            PersistMeta(end);
        }
    }

    public async Task<bool> VerifyAndFinalizeAsync(CancellationToken ct = default) {
        if (_handle is not null) {
            _handle.Dispose();
            _handle = null;
        }

        string actualHash;
        await using (var fs = new FileStream(_partPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true)) {
            byte[] hashBytes = await SHA256.HashDataAsync(fs, ct);
            actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
        }

        if (!string.Equals(actualHash, _meta.Sha256Hex, StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        File.Move(_partPath, _finalPath, overwrite: true);
        TryDeleteMeta();
        return true;
    }

    public void CleanupIncomplete() {
        if (_handle is not null) {
            _handle.Dispose();
            _handle = null;
        }

        TryDeleteFile(_partPath);
        TryDeleteMeta();
    }

    public static async Task<string> ComputeFileSha256Async(string path, CancellationToken ct = default) {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        byte[] hash = await SHA256.HashDataAsync(fs, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private void PersistMeta(long bytesWritten) {
        try {
            var updated = _meta with { BytesWritten = bytesWritten };
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(updated, FileTransferJsonContext.Default.PartMetadata);
            File.WriteAllBytes(_metaPath, bytes);
        } catch {
            // Best-effort metadata update.
        }
    }

    private void TryDeleteMeta() => TryDeleteFile(_metaPath);

    private static void TryDeleteFile(string path) {
        try {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        } catch {
            // Ignore cleanup failure.
        }
    }

    public ValueTask DisposeAsync() {
        if (_handle is not null) {
            _handle.Dispose();
            _handle = null;
        }

        return ValueTask.CompletedTask;
    }
}
