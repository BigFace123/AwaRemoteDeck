using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;

namespace RemoteDeck.RelayServer.State;

public sealed record PairCodeSnapshot(
    string Code,
    string HostIpKey,
    string HostName,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    int Attempts,
    bool InUse);

public sealed class PairCodeEntry {
    public required string Code { get; init; }
    public required string HostIpKey { get; init; }
    public required string HostName { get; init; }
    public required WebSocket HostSocket { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public int Attempts;
    public int InUseFlag; // 0 = free, 1 = active assist/session
    public Func<Task>? OnRevokedAsync { get; set; }

    public bool TryMarkInUse() => Interlocked.CompareExchange(ref InUseFlag, 1, 0) == 0;
    public void ReleaseInUse() => Interlocked.Exchange(ref InUseFlag, 0);
}

public sealed class PairCodeRegistry {
    private readonly Func<ServerConfig> _configAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly AuditRingBuffer? _audit;
    private readonly ConcurrentDictionary<string, PairCodeEntry> _codes = new(StringComparer.Ordinal);

    public PairCodeRegistry(Func<ServerConfig> configAccessor, TimeProvider? timeProvider = null, AuditRingBuffer? audit = null) {
        _configAccessor = configAccessor;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _audit = audit;
    }

    public PairCodeEntry? Issue(string hostIpKey, string hostName, WebSocket hostSocket) {
        var cfg = _configAccessor();
        if (!cfg.AllowNewPairCodes) {
            return null;
        }

        CleanupExpired();
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.AddSeconds(Math.Max(30, cfg.PairCodeTtlSeconds));

        for (int attempt = 0; attempt < 20; attempt++) {
            string code = GenerateCode();
            var entry = new PairCodeEntry {
                Code = code,
                HostIpKey = hostIpKey,
                HostName = string.IsNullOrWhiteSpace(hostName) ? "被控端" : hostName,
                HostSocket = hostSocket,
                CreatedAt = now,
                ExpiresAt = expiresAt
            };

            if (_codes.TryAdd(code, entry)) {
                _audit?.Add("pair", $"已签发临时配对码（来源 {hostIpKey}，TTL {cfg.PairCodeTtlSeconds}s）", hostIpKey);
                return entry;
            }
        }

        return null;
    }

    public bool TryLookup(string? rawCode, out PairCodeEntry? entry, out string errorCode) {
        entry = null;
        errorCode = "not_found";

        string code = NormalizeCode(rawCode);
        if (code.Length == 0) {
            return false;
        }

        CleanupExpired();
        var now = _timeProvider.GetUtcNow();
        int maxAttempts = _configAccessor().PairCodeMaxAttempts;

        // Constant-time scan over active codes to avoid leaking prefix matches.
        PairCodeEntry? matched = null;
        byte[] targetBytes = Encoding.ASCII.GetBytes(code);
        foreach (var kv in _codes) {
            byte[] candidateBytes = Encoding.ASCII.GetBytes(kv.Key);
            if (candidateBytes.Length == targetBytes.Length &&
                CryptographicOperations.FixedTimeEquals(candidateBytes, targetBytes)) {
                matched = kv.Value;
            }
        }

        if (matched is null) {
            return false;
        }

        if (matched.ExpiresAt <= now) {
            _codes.TryRemove(matched.Code, out _);
            errorCode = "expired";
            return false;
        }

        int attempts = Interlocked.Increment(ref matched.Attempts);
        if (attempts > maxAttempts) {
            _codes.TryRemove(matched.Code, out _);
            errorCode = "expired";
            return false;
        }

        if (Volatile.Read(ref matched.InUseFlag) == 1) {
            errorCode = "busy";
            entry = matched;
            return false;
        }

        entry = matched;
        errorCode = string.Empty;
        return true;
    }

    public bool Revoke(string? rawCode, bool auditLog = true) {
        string code = NormalizeCode(rawCode);
        if (_codes.TryRemove(code, out var removed)) {
            if (auditLog) {
                _audit?.Add("pair", $"配对码已作废（来源 {removed.HostIpKey}）", removed.HostIpKey);
            }

            if (removed.OnRevokedAsync is not null) {
                _ = removed.OnRevokedAsync();
            }

            return true;
        }

        return false;
    }

    public void RemoveBySocket(WebSocket socket) {
        foreach (var kv in _codes) {
            if (ReferenceEquals(kv.Value.HostSocket, socket)) {
                _codes.TryRemove(kv.Key, out _);
            }
        }
    }

    public IReadOnlyList<PairCodeSnapshot> GetActiveSnapshots() {
        CleanupExpired();
        return _codes.Values
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => new PairCodeSnapshot(
                c.Code,
                c.HostIpKey,
                c.HostName,
                c.CreatedAt,
                c.ExpiresAt,
                Volatile.Read(ref c.Attempts),
                Volatile.Read(ref c.InUseFlag) == 1))
            .ToList();
    }

    public void CleanupExpired() {
        var now = _timeProvider.GetUtcNow();
        foreach (var kv in _codes) {
            if (kv.Value.ExpiresAt <= now) {
                _codes.TryRemove(kv.Key, out _);
            }
        }
    }

    public static string NormalizeCode(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw) {
            if (c is ' ' or '-' or '\t' or '\r' or '\n') {
                continue;
            }

            sb.Append(char.ToUpperInvariant(c));
        }

        return sb.ToString();
    }

    private static string GenerateCode() {
        // 9-digit numeric code grouped as XXX-XXX-XXX for clarity.
        Span<char> digits = stackalloc char[9];
        for (int i = 0; i < 9; i++) {
            digits[i] = (char)('0' + RandomNumberGenerator.GetInt32(0, 10));
        }

        return new string(digits);
    }
}
