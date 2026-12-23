using System.Collections.Concurrent;
using System.Net;

namespace RemoteDeck.RelayServer.State;

public sealed record IpBanEntry(
    string Key,
    string Reason,
    int FailureCount,
    int TierIndex,
    DateTimeOffset BannedAt,
    DateTimeOffset ExpiresAt);

public sealed class IpBanGuard {
    private readonly Func<ServerConfig> _configAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly AuditRingBuffer? _audit;

    private readonly ConcurrentDictionary<string, FailureBucket> _buckets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IpBanEntry> _bans = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastLogAt = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _unauthActiveByIp = new(StringComparer.Ordinal);
    private int _unauthActiveGlobal;

    private sealed class FailureBucket {
        public readonly object Sync = new();
        public readonly List<DateTimeOffset> GeneralFailures = [];
        public readonly List<DateTimeOffset> VersionFailures = [];
        public int EscalationCount;
        public DateTimeOffset? LastBanEndedAt;
    }

    public IpBanGuard(Func<ServerConfig> configAccessor, TimeProvider? timeProvider = null, AuditRingBuffer? audit = null) {
        _configAccessor = configAccessor;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _audit = audit;
    }

    public static string NormalizeKey(IPAddress? address) {
        if (address is null) {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6) {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) {
            return address.ToString();
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out int written) || written != 16) {
            return address.ToString();
        }

        // Aggregate IPv6 by /64 prefix.
        bytes.Slice(8, 8).Clear();
        return new IPAddress(bytes).ToString() + "/64";
    }

    public bool IsExempt(IPAddress? address) {
        if (address is null) {
            return false;
        }

        if (address.IsIPv4MappedToIPv6) {
            address = address.MapToIPv4();
        }

        var cfg = _configAccessor();
        return MatchesAny(address, cfg.KnownProxies) || MatchesAny(address, cfg.IpAllowList);
    }

    public bool IsBanned(IPAddress? address, out IpBanEntry? entry) {
        entry = null;
        if (IsExempt(address)) {
            return false;
        }

        string key = NormalizeKey(address);
        if (!_bans.TryGetValue(key, out var found)) {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        if (found.ExpiresAt <= now) {
            _bans.TryRemove(key, out _);
            return false;
        }

        entry = found;
        return true;
    }

    public bool ShouldLogBannedHit(string key) {
        var now = _timeProvider.GetUtcNow();
        if (_lastLogAt.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(30)) {
            return false;
        }

        _lastLogAt[key] = now;
        return true;
    }

    public bool RecordFailure(IPAddress? address, string reason, bool isVersionMismatch = false) {
        if (IsExempt(address)) {
            return false;
        }

        string key = NormalizeKey(address);
        var cfg = _configAccessor().IpBan;
        var now = _timeProvider.GetUtcNow();
        var window = TimeSpan.FromSeconds(cfg.WindowSeconds);
        var bucket = _buckets.GetOrAdd(key, _ => new FailureBucket());

        bool triggeredBan = false;
        IpBanEntry? newEntry = null;

        lock (bucket.Sync) {
            Prune(bucket.GeneralFailures, now - window);
            Prune(bucket.VersionFailures, now - window);

            int failureCount;
            int threshold;
            if (isVersionMismatch) {
                bucket.VersionFailures.Add(now);
                failureCount = bucket.VersionFailures.Count;
                threshold = cfg.VersionErrorMaxFailures;
            } else {
                bucket.GeneralFailures.Add(now);
                failureCount = bucket.GeneralFailures.Count;
                threshold = cfg.MaxFailures;
            }

            if (failureCount >= threshold) {
                if (bucket.LastBanEndedAt is DateTimeOffset lastEnd &&
                    now - lastEnd > TimeSpan.FromHours(cfg.EscalationResetHours)) {
                    bucket.EscalationCount = 0;
                }

                int tierIndex = Math.Min(bucket.EscalationCount, cfg.BanTiersMinutes.Length - 1);
                int minutes = Math.Max(1, cfg.BanTiersMinutes[tierIndex]);
                var expiresAt = now.AddMinutes(minutes);

                newEntry = new IpBanEntry(key, reason, failureCount, tierIndex, now, expiresAt);
                _bans[key] = newEntry;

                bucket.EscalationCount++;
                bucket.LastBanEndedAt = expiresAt;
                bucket.GeneralFailures.Clear();
                bucket.VersionFailures.Clear();
                triggeredBan = true;
            }
        }

        if (triggeredBan && newEntry is not null) {
            _audit?.Add("ban", $"IP {key} 已封禁 { (int)Math.Ceiling((newEntry.ExpiresAt - newEntry.BannedAt).TotalMinutes) } 分钟（原因：{reason}，阶梯 {newEntry.TierIndex + 1}）", key);
        }

        return triggeredBan;
    }

    public bool TryAcquireUnauthSlot(IPAddress? address, out string key) {
        key = NormalizeKey(address);
        if (IsExempt(address)) {
            return true;
        }

        var cfg = _configAccessor().IpBan;
        int newGlobal = Interlocked.Increment(ref _unauthActiveGlobal);
        if (newGlobal > cfg.MaxConcurrentUnauthGlobal) {
            Interlocked.Decrement(ref _unauthActiveGlobal);
            return false;
        }

        string capturedKey = key;
        int newPerIp = _unauthActiveByIp.AddOrUpdate(capturedKey, 1, (_, cur) => cur + 1);
        if (newPerIp > cfg.MaxConcurrentUnauthPerIp) {
            ReleaseUnauthSlot(capturedKey);
            return false;
        }

        return true;
    }

    public void ReleaseUnauthSlot(string key) {
        if (key == "unknown" || string.IsNullOrEmpty(key)) {
            return;
        }

        int updated = _unauthActiveByIp.AddOrUpdate(key, 0, (_, cur) => cur > 0 ? cur - 1 : 0);
        if (updated == 0) {
            _unauthActiveByIp.TryRemove(new KeyValuePair<string, int>(key, 0));
        }

        int g = Interlocked.Decrement(ref _unauthActiveGlobal);
        if (g < 0) {
            Interlocked.Exchange(ref _unauthActiveGlobal, 0);
        }
    }

    public bool Unban(string key) {
        bool removed = _bans.TryRemove(key, out _);
        if (removed) {
            _audit?.Add("unban", $"管理员已手动解封 {key}", key);
        }

        return removed;
    }

    public IReadOnlyList<IpBanEntry> GetActiveBans() {
        CleanupExpired();
        return _bans.Values.OrderByDescending(b => b.BannedAt).ToList();
    }

    public void CleanupExpired() {
        var now = _timeProvider.GetUtcNow();
        foreach (var kv in _bans) {
            if (kv.Value.ExpiresAt <= now) {
                _bans.TryRemove(kv.Key, out _);
            }
        }
    }

    private static void Prune(List<DateTimeOffset> list, DateTimeOffset cutoff) {
        int removeCount = 0;
        while (removeCount < list.Count && list[removeCount] < cutoff) {
            removeCount++;
        }

        if (removeCount > 0) {
            list.RemoveRange(0, removeCount);
        }
    }

    private static bool MatchesAny(IPAddress address, IReadOnlyList<string> entries) {
        foreach (string raw in entries) {
            if (string.IsNullOrWhiteSpace(raw)) {
                continue;
            }

            string trimmed = raw.Trim();
            if (IPNetwork.TryParse(trimmed, out var network)) {
                if (network.Contains(address)) {
                    return true;
                }
            } else if (IPAddress.TryParse(trimmed, out var ip)) {
                if (ip.IsIPv4MappedToIPv6) {
                    ip = ip.MapToIPv4();
                }

                if (ip.Equals(address)) {
                    return true;
                }
            }
        }

        return false;
    }
}
