using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using RemoteDeck.Protocol;

namespace RemoteDeck.RelayServer.State;

public sealed record SessionSnapshot(
    string SessionId,
    string CallerIpKey,
    string CalleeIpKey,
    DateTimeOffset CreatedAt,
    long BytesRelayed,
    int ActiveDataChannels);

public sealed class DataChannelPair {
    private readonly object _sync = new();
    public WebSocket? CallerSocket { get; private set; }
    public WebSocket? CalleeSocket { get; private set; }
    public TaskCompletionSource<(WebSocket Caller, WebSocket Callee)> ReadyTcs { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool TryAttach(SessionRole role, WebSocket socket) {
        lock (_sync) {
            if (role == SessionRole.Caller) {
                if (CallerSocket is not null) {
                    return false;
                }

                CallerSocket = socket;
            } else {
                if (CalleeSocket is not null) {
                    return false;
                }

                CalleeSocket = socket;
            }

            if (CallerSocket is not null && CalleeSocket is not null) {
                ReadyTcs.TrySetResult((CallerSocket, CalleeSocket));
            }

            return true;
        }
    }

    public async Task CloseAllAsync(string reason) {
        WebSocket? caller;
        WebSocket? callee;
        lock (_sync) {
            caller = CallerSocket;
            callee = CalleeSocket;
        }

        ReadyTcs.TrySetCanceled();
        await SessionRegistry.SafeCloseAsync(caller, reason);
        await SessionRegistry.SafeCloseAsync(callee, reason);
    }
}

public sealed class ActiveSession {
    public required string SessionId { get; init; }
    public required string PairCode { get; init; }
    public required string CallerIpKey { get; init; }
    public required string CalleeIpKey { get; init; }
    public required byte[] CallerToken { get; init; }
    public required byte[] CalleeToken { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset TokensExpireAt { get; init; }
    public required WebSocket CallerControl { get; init; }
    public required WebSocket CalleeControl { get; init; }

    public long BytesRelayed;
    public int ClosedFlag;

    public ConcurrentDictionary<ChannelType, DataChannelPair> Channels { get; } = new();

    public bool VerifyRoleToken(SessionRole role, ReadOnlySpan<byte> presentedToken, DateTimeOffset now) {
        if (presentedToken.Length != ProtocolConstants.RoleTokenLength) {
            return false;
        }

        if (now > TokensExpireAt) {
            return false;
        }

        byte[] expected = role == SessionRole.Caller ? CallerToken : CalleeToken;
        return CryptographicOperations.FixedTimeEquals(expected, presentedToken);
    }

    public int CountActiveChannels() {
        int count = 0;
        foreach (var pair in Channels.Values) {
            if (pair.CallerSocket is not null && pair.CalleeSocket is not null) {
                count++;
            }
        }

        return count;
    }
}

public sealed class SessionRegistry {
    private readonly Func<ServerConfig> _configAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly PairCodeRegistry _pairCodes;
    private readonly AuditRingBuffer? _audit;

    private readonly ConcurrentDictionary<string, ActiveSession> _sessions = new(StringComparer.Ordinal);
    private long _totalBytesRelayed;

    public long TotalBytesRelayed => Interlocked.Read(ref _totalBytesRelayed);

    public SessionRegistry(
        Func<ServerConfig> configAccessor,
        PairCodeRegistry pairCodes,
        TimeProvider? timeProvider = null,
        AuditRingBuffer? audit = null) {

        _configAccessor = configAccessor;
        _pairCodes = pairCodes;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _audit = audit;
    }

    public ActiveSession Create(
        string pairCode,
        string callerIpKey,
        string calleeIpKey,
        WebSocket callerControl,
        WebSocket calleeControl) {

        var now = _timeProvider.GetUtcNow();
        int ttl = Math.Max(10, _configAccessor().RoleTokenTtlSeconds);

        string sessionId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var session = new ActiveSession {
            SessionId = sessionId,
            PairCode = pairCode,
            CallerIpKey = callerIpKey,
            CalleeIpKey = calleeIpKey,
            CallerToken = RandomNumberGenerator.GetBytes(ProtocolConstants.RoleTokenLength),
            CalleeToken = RandomNumberGenerator.GetBytes(ProtocolConstants.RoleTokenLength),
            CreatedAt = now,
            TokensExpireAt = now.AddSeconds(ttl),
            CallerControl = callerControl,
            CalleeControl = calleeControl
        };

        _sessions[sessionId] = session;
        _audit?.Add("session", $"会话 {sessionId} 已建立（主控 {callerIpKey} ↔ 被控 {calleeIpKey}）", callerIpKey);
        return session;
    }

    public ActiveSession? Find(string sessionId) {
        _sessions.TryGetValue(sessionId, out var session);
        return session;
    }

    public void AddRelayedBytes(ActiveSession session, long count) {
        Interlocked.Add(ref session.BytesRelayed, count);
        Interlocked.Add(ref _totalBytesRelayed, count);
    }

    public async Task<bool> CloseSessionAsync(string sessionId, string reason, bool byAdmin = false) {
        if (!_sessions.TryRemove(sessionId, out var session)) {
            return false;
        }

        if (Interlocked.Exchange(ref session.ClosedFlag, 1) == 1) {
            return false;
        }

        _pairCodes.Revoke(session.PairCode, auditLog: false);

        foreach (var pair in session.Channels.Values) {
            await pair.CloseAllAsync(reason);
        }

        await SafeCloseAsync(session.CallerControl, reason);
        await SafeCloseAsync(session.CalleeControl, reason);

        string actor = byAdmin ? "管理员强制断开" : "会话已结束";
        _audit?.Add("session", $"{actor} {sessionId}（{reason}）", session.CallerIpKey);
        return true;
    }

    public async Task CloseAllAsync(string reason) {
        foreach (string id in _sessions.Keys.ToList()) {
            await CloseSessionAsync(id, reason);
        }
    }

    public IReadOnlyList<SessionSnapshot> GetSnapshots() {
        return _sessions.Values
            .OrderByDescending(s => s.CreatedAt)
            .Select(s => new SessionSnapshot(
                s.SessionId,
                s.CallerIpKey,
                s.CalleeIpKey,
                s.CreatedAt,
                Interlocked.Read(ref s.BytesRelayed),
                s.CountActiveChannels()))
            .ToList();
    }

    public static async Task SafeCloseAsync(WebSocket? socket, string reason) {
        if (socket is null) {
            return;
        }

        try {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived) {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, cts.Token);
            }
        } catch {
            try {
                socket.Abort();
            } catch {
                // Ignore abort errors.
            }
        }
    }
}
