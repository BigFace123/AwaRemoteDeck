using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteDeck.RelayServer.State;

public sealed record AuditLogEntry(
    long Id,
    DateTimeOffset Timestamp,
    string Category,
    string Message,
    string? SourceKey = null);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AuditLogEntry))]
public partial class AuditJsonContext : JsonSerializerContext;

public sealed class AuditRingBuffer {
    private readonly int _capacity;
    private readonly ConcurrentQueue<AuditLogEntry> _entries = new();
    private readonly Func<ServerConfig>? _configAccessor;
    private readonly string? _baseDirectory;
    private readonly object _fileLock = new();
    private long _nextId;

    public AuditRingBuffer(int capacity = 500, Func<ServerConfig>? configAccessor = null, string? baseDirectory = null) {
        _capacity = Math.Max(16, capacity);
        _configAccessor = configAccessor;
        _baseDirectory = baseDirectory;
    }

    public AuditLogEntry Add(string category, string message, string? sourceKey = null) {
        long id = Interlocked.Increment(ref _nextId);
        var entry = new AuditLogEntry(id, DateTimeOffset.UtcNow, category, message, sourceKey);
        _entries.Enqueue(entry);

        while (_entries.Count > _capacity && _entries.TryDequeue(out _)) {
        }

        TryAppendJsonl(entry);
        return entry;
    }

    public IReadOnlyList<AuditLogEntry> GetRecent(string? category = null, int limit = 200) {
        var snapshot = _entries.ToArray();
        IEnumerable<AuditLogEntry> query = snapshot.Reverse();
        if (!string.IsNullOrWhiteSpace(category) && !string.Equals(category, "all", StringComparison.OrdinalIgnoreCase)) {
            query = query.Where(e => string.Equals(e.Category, category, StringComparison.OrdinalIgnoreCase));
        }

        return query.Take(Math.Clamp(limit, 1, _capacity)).ToList();
    }

    private void TryAppendJsonl(AuditLogEntry entry) {
        var cfg = _configAccessor?.Invoke();
        if (cfg is null || !cfg.EnableRollingJsonlLog || string.IsNullOrWhiteSpace(cfg.JsonlLogPath)) {
            return;
        }

        try {
            string logPath = Path.IsPathRooted(cfg.JsonlLogPath)
                ? cfg.JsonlLogPath
                : Path.Combine(_baseDirectory ?? AppContext.BaseDirectory, cfg.JsonlLogPath);
            string line = JsonSerializer.Serialize(entry, AuditJsonContext.Default.AuditLogEntry) + "\n";
            lock (_fileLock) {
                var info = new FileInfo(logPath);
                if (info.Exists && info.Length > 10 * 1024 * 1024) {
                    string backup = logPath + ".1";
                    File.Move(logPath, backup, overwrite: true);
                }

                File.AppendAllText(logPath, line);
            }
        } catch {
            // Never break relay path on log I/O failure.
        }
    }
}
