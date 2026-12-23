using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using RemoteDeck.Protocol;
using RemoteDeck.RelayServer.State;

namespace RemoteDeck.RelayServer;

public sealed class RelayWebSocketHandler {
    private readonly ServerConfigStore _configStore;
    private readonly IpBanGuard _ipBan;
    private readonly PairCodeRegistry _pairCodes;
    private readonly SessionRegistry _sessions;
    private readonly AuditRingBuffer _audit;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<AssistApprovedMessage?>> _pendingAssists = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<WebSocket, ActiveSession> _socketSessions = new();
    private readonly ConcurrentDictionary<WebSocket, SemaphoreSlim> _sendLocks = new();

    public RelayWebSocketHandler(
        ServerConfigStore configStore,
        IpBanGuard ipBan,
        PairCodeRegistry pairCodes,
        SessionRegistry sessions,
        AuditRingBuffer audit) {

        _configStore = configStore;
        _ipBan = ipBan;
        _pairCodes = pairCodes;
        _sessions = sessions;
        _audit = audit;
    }

    public async Task HandleAsync(HttpContext context) {
        if (!context.WebSockets.IsWebSocketRequest) {
            _ipBan.RecordFailure(context.Connection.RemoteIpAddress, "非法 WebSocket 升级请求");
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Bad Request");
            return;
        }

        var remoteIp = context.Connection.RemoteIpAddress;
        if (!_ipBan.TryAcquireUnauthSlot(remoteIp, out string ipKey)) {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.Response.WriteAsync("Too Many Requests");
            return;
        }

        bool slotReleased = false;
        void ReleaseSlotOnce() {
            if (!slotReleased) {
                slotReleased = true;
                _ipBan.ReleaseUnauthSlot(ipKey);
            }
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        _sendLocks[socket] = new SemaphoreSlim(1, 1);

        try {
            var cfg = _configStore.Current;
            using var firstFrameCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            firstFrameCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(2, cfg.UnauthFirstFrameTimeoutSeconds)));

            byte[]? firstMessage;
            try {
                firstMessage = await ReceiveWholeBinaryMessageAsync(socket, ProtocolConstants.MaxControlPayloadBytes + ProtocolConstants.HeaderSize, firstFrameCts.Token);
            } catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) {
                _ipBan.RecordFailure(remoteIp, "建连超时未提交首帧");
                _audit.Add("proto", $"未鉴权连接超时（{ipKey}）", ipKey);
                await SessionRegistry.SafeCloseAsync(socket, "Auth timeout");
                return;
            } catch (ProtocolViolationException ex) {
                _ipBan.RecordFailure(remoteIp, ex.Message);
                await SessionRegistry.SafeCloseAsync(socket, "Protocol error");
                return;
            }

            if (firstMessage is null) {
                return;
            }

            var parseErr = FrameHeader.TryParse(firstMessage, out var header, out var payload);
            if (parseErr == FrameParseError.UnsupportedVersion) {
                await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                    MsgType.VersionMismatch,
                    new VersionMismatchMessage(header.Version, ProtocolConstants.CurrentVersion, "版本不匹配，请更新客户端或服务端"),
                    ProtocolJsonContext.Default.VersionMismatchMessage), context.RequestAborted);
                _ipBan.RecordFailure(remoteIp, $"版本不匹配 (client={header.Version})", isVersionMismatch: true);
                await SessionRegistry.SafeCloseAsync(socket, "Version mismatch");
                return;
            }

            if (parseErr != FrameParseError.None) {
                _ipBan.RecordFailure(remoteIp, $"非法首帧: {parseErr}");
                await SessionRegistry.SafeCloseAsync(socket, "Invalid frame");
                return;
            }

            switch (header.Type) {
                case MsgType.PairRequest:
                    if (!ProtocolJson.TryDecodePayload(payload, ProtocolJsonContext.Default.PairRequestMessage, out var pairReq) || pairReq is null) {
                        _ipBan.RecordFailure(remoteIp, "PairRequest JSON 解析失败");
                        return;
                    }

                    if (pairReq.ProtocolVersion != ProtocolConstants.CurrentVersion) {
                        await SendVersionMismatchAndCloseAsync(socket, remoteIp, pairReq.ProtocolVersion, context.RequestAborted);
                        return;
                    }

                    ReleaseSlotOnce();
                    await HandleHostControlAsync(socket, remoteIp, ipKey, pairReq, context.RequestAborted);
                    break;

                case MsgType.AssistRequest:
                    if (!ProtocolJson.TryDecodePayload(payload, ProtocolJsonContext.Default.AssistRequestMessage, out var assistReq) || assistReq is null) {
                        _ipBan.RecordFailure(remoteIp, "AssistRequest JSON 解析失败");
                        return;
                    }

                    if (assistReq.ProtocolVersion != ProtocolConstants.CurrentVersion) {
                        await SendVersionMismatchAndCloseAsync(socket, remoteIp, assistReq.ProtocolVersion, context.RequestAborted);
                        return;
                    }

                    ReleaseSlotOnce();
                    await HandleCallerControlAsync(socket, remoteIp, ipKey, assistReq, context.RequestAborted);
                    break;

                case MsgType.AttachData:
                    if (!ProtocolJson.TryDecodePayload(payload, ProtocolJsonContext.Default.AttachDataMessage, out var attachReq) || attachReq is null) {
                        _ipBan.RecordFailure(remoteIp, "AttachData JSON 解析失败");
                        return;
                    }

                    if (attachReq.ProtocolVersion != ProtocolConstants.CurrentVersion) {
                        await SendVersionMismatchAndCloseAsync(socket, remoteIp, attachReq.ProtocolVersion, context.RequestAborted);
                        return;
                    }

                    ReleaseSlotOnce();
                    await HandleAttachDataAsync(socket, remoteIp, ipKey, attachReq, context.RequestAborted);
                    break;

                default:
                    _ipBan.RecordFailure(remoteIp, $"未鉴权状态发送非法 MsgType: {header.Type}");
                    await SessionRegistry.SafeCloseAsync(socket, "Unauthorized frame");
                    break;
            }
        } catch (WebSocketException) {
            // Normal abrupt disconnect.
        } catch (OperationCanceledException) {
            // Shutdown or disconnect.
        } finally {
            ReleaseSlotOnce();
            _pairCodes.RemoveBySocket(socket);
            if (_socketSessions.TryRemove(socket, out var session)) {
                await _sessions.CloseSessionAsync(session.SessionId, "对端连接已断开");
            }

            if (_sendLocks.TryRemove(socket, out var sem)) {
                sem.Dispose();
            }
        }
    }

    private async Task HandleHostControlAsync(
        WebSocket socket,
        IPAddress? remoteIp,
        string ipKey,
        PairRequestMessage req,
        CancellationToken ct) {

        if (!_configStore.Current.AllowNewPairCodes) {
            await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                MsgType.PairRejected,
                new ErrorMessage("pair_disabled", "服务端当前已暂停生成新的协助码"),
                ProtocolJsonContext.Default.ErrorMessage), ct);
            await SessionRegistry.SafeCloseAsync(socket, "Pair disabled");
            return;
        }

        var entry = _pairCodes.Issue(ipKey, req.HostName ?? "被控端", socket);
        if (entry is null) {
            await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                MsgType.PairRejected,
                new ErrorMessage("pair_failed", "无法生成协助码，请稍后重试"),
                ProtocolJsonContext.Default.ErrorMessage), ct);
            return;
        }

        entry.OnRevokedAsync = () => SessionRegistry.SafeCloseAsync(socket, "Pair code revoked");
        await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
            MsgType.PairIssued,
            new PairIssuedMessage(entry.Code, entry.ExpiresAt.ToUnixTimeSeconds(), (int)(entry.ExpiresAt - entry.CreatedAt).TotalSeconds),
            ProtocolJsonContext.Default.PairIssuedMessage), ct);

        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested) {
            byte[]? msg = await ReceiveWholeBinaryMessageAsync(socket, ProtocolConstants.MaxControlPayloadBytes + ProtocolConstants.HeaderSize, ct);
            if (msg is null) {
                break;
            }

            if (FrameHeader.TryParse(msg, out var hdr, out var body) != FrameParseError.None) {
                _ipBan.RecordFailure(remoteIp, "被控控制通道非法帧");
                break;
            }

            switch (hdr.Type) {
                case MsgType.Ping:
                    await SendFrameAsync(socket, FrameHeader.Encode(MsgType.Pong, ReadOnlySpan<byte>.Empty), ct);
                    break;

                case MsgType.AssistApproved:
                    if (ProtocolJson.TryDecodePayload(body, ProtocolJsonContext.Default.AssistApprovedMessage, out var approved) &&
                        approved is not null &&
                        _pendingAssists.TryRemove(approved.RequestId, out var tcsApprove)) {
                        tcsApprove.TrySetResult(approved);
                    }

                    break;

                case MsgType.AssistDenied:
                    if (ProtocolJson.TryDecodePayload(body, ProtocolJsonContext.Default.AssistDeniedMessage, out var denied) &&
                        denied is not null &&
                        _pendingAssists.TryRemove(denied.RequestId, out var tcsDeny)) {
                        tcsDeny.TrySetResult(null);
                    }

                    break;

                case MsgType.PairRefresh:
                    _pairCodes.Revoke(entry.Code, auditLog: false);
                    var refreshed = _pairCodes.Issue(ipKey, req.HostName ?? "被控端", socket);
                    if (refreshed is null) {
                        await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                            MsgType.PairRejected,
                            new ErrorMessage("pair_disabled", "服务端当前已暂停生成新的协助码"),
                            ProtocolJsonContext.Default.ErrorMessage), ct);
                        return;
                    }

                    entry = refreshed;
                    entry.OnRevokedAsync = () => SessionRegistry.SafeCloseAsync(socket, "Pair code revoked");
                    await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                        MsgType.PairIssued,
                        new PairIssuedMessage(entry.Code, entry.ExpiresAt.ToUnixTimeSeconds(), (int)(entry.ExpiresAt - entry.CreatedAt).TotalSeconds),
                        ProtocolJsonContext.Default.PairIssuedMessage), ct);
                    break;

                case MsgType.Disconnect:
                    return;
            }
        }
    }

    private async Task HandleCallerControlAsync(
        WebSocket socket,
        IPAddress? remoteIp,
        string ipKey,
        AssistRequestMessage req,
        CancellationToken ct) {

        if (!_pairCodes.TryLookup(req.PairCode, out var pair, out string errCode)) {
            if (errCode == "busy") {
                await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                    MsgType.Error,
                    new ErrorMessage("busy", "该协助码正在使用中"),
                    ProtocolJsonContext.Default.ErrorMessage), ct);
                _audit.Add("pair", $"主控 {ipKey} 尝试接入忙配对码", ipKey);
                await SessionRegistry.SafeCloseAsync(socket, "Pair busy");
                return;
            }

            _ipBan.RecordFailure(remoteIp, "无效或过期配对码");
            await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                MsgType.Error,
                new ErrorMessage(errCode, errCode == "expired" ? "配对码已过期" : "配对码无效或不存在"),
                ProtocolJsonContext.Default.ErrorMessage), ct);
            await SessionRegistry.SafeCloseAsync(socket, "Invalid pair code");
            return;
        }

        if (pair is null || !pair.TryMarkInUse()) {
            await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                MsgType.Error,
                new ErrorMessage("busy", "该协助码正在使用中"),
                ProtocolJsonContext.Default.ErrorMessage), ct);
            await SessionRegistry.SafeCloseAsync(socket, "Pair busy");
            return;
        }

        string requestId = Guid.NewGuid().ToString("N");
        var waitConsent = new TaskCompletionSource<AssistApprovedMessage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingAssists[requestId] = waitConsent;

        try {
            await SendFrameAsync(pair.HostSocket, ProtocolJson.EncodeFrame(
                MsgType.AssistIncoming,
                new AssistIncomingMessage(requestId, req.ControllerName ?? "协助者", ipKey),
                ProtocolJsonContext.Default.AssistIncomingMessage), ct);

            using var consentCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            consentCts.CancelAfter(TimeSpan.FromSeconds(60));
            AssistApprovedMessage? approved;
            try {
                approved = await waitConsent.Task.WaitAsync(consentCts.Token);
            } catch (OperationCanceledException) {
                approved = null;
            }

            if (approved is null) {
                pair.ReleaseInUse();
                await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                    MsgType.AssistDenied,
                    new AssistDeniedMessage(requestId, "对方已拒绝或超时未响应"),
                    ProtocolJsonContext.Default.AssistDeniedMessage), ct);
                return;
            }

            var session = _sessions.Create(pair.Code, ipKey, pair.HostIpKey, socket, pair.HostSocket);
            _socketSessions[socket] = session;
            _socketSessions[pair.HostSocket] = session;

            int ttl = _configStore.Current.RoleTokenTtlSeconds;

            // Issue DISTINCT CallerToken and CalleeToken.
            await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
                MsgType.SessionReady,
                new SessionReadyMessage(
                    session.SessionId,
                    SessionRole.Caller,
                    Convert.ToBase64String(session.CallerToken),
                    ttl,
                    approved.AllowControl,
                    approved.AllowFileTransfer,
                    pair.HostName),
                ProtocolJsonContext.Default.SessionReadyMessage), ct);

            await SendFrameAsync(pair.HostSocket, ProtocolJson.EncodeFrame(
                MsgType.SessionReady,
                new SessionReadyMessage(
                    session.SessionId,
                    SessionRole.Callee,
                    Convert.ToBase64String(session.CalleeToken),
                    ttl,
                    approved.AllowControl,
                    approved.AllowFileTransfer,
                    req.ControllerName ?? "协助者"),
                ProtocolJsonContext.Default.SessionReadyMessage), ct);

            while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested) {
                byte[]? msg = await ReceiveWholeBinaryMessageAsync(socket, ProtocolConstants.MaxControlPayloadBytes + ProtocolConstants.HeaderSize, ct);
                if (msg is null) {
                    break;
                }

                if (FrameHeader.TryParse(msg, out var hdr, out _) != FrameParseError.None) {
                    break;
                }

                if (hdr.Type == MsgType.Ping) {
                    await SendFrameAsync(socket, FrameHeader.Encode(MsgType.Pong, ReadOnlySpan<byte>.Empty), ct);
                } else if (hdr.Type == MsgType.Disconnect) {
                    break;
                }
            }
        } finally {
            _pendingAssists.TryRemove(requestId, out _);
            pair.ReleaseInUse();
        }
    }

    private async Task HandleAttachDataAsync(
        WebSocket socket,
        IPAddress? remoteIp,
        string ipKey,
        AttachDataMessage req,
        CancellationToken ct) {

        var session = _sessions.Find(req.SessionId);
        byte[] presentedToken;
        try {
            presentedToken = Convert.FromBase64String(req.RoleTokenBase64);
        } catch (FormatException) {
            _ipBan.RecordFailure(remoteIp, "RoleToken Base64 格式错误");
            await SessionRegistry.SafeCloseAsync(socket, "Invalid token");
            return;
        }

        if (session is null ||
            !Enum.IsDefined(req.Role) ||
            !Enum.IsDefined(req.Channel) ||
            !session.VerifyRoleToken(req.Role, presentedToken, DateTimeOffset.UtcNow)) {

            _ipBan.RecordFailure(remoteIp, "无效、过期或角色不匹配的 RoleToken");
            await SessionRegistry.SafeCloseAsync(socket, "Invalid token");
            return;
        }

        var pair = session.Channels.GetOrAdd(req.Channel, _ => new DataChannelPair());
        if (!pair.TryAttach(req.Role, socket)) {
            _ipBan.RecordFailure(remoteIp, $"同侧角色重复抢位 ({req.Role}/{req.Channel})");
            await SessionRegistry.SafeCloseAsync(socket, "Role already attached");
            return;
        }

        (WebSocket Caller, WebSocket Callee) ready;
        try {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _configStore.Current.RoleTokenTtlSeconds)));
            ready = await pair.ReadyTcs.Task.WaitAsync(waitCts.Token);
        } catch (Exception) {
            await pair.CloseAllAsync("Data attach timeout");
            return;
        }

        byte[] readyFrame = ProtocolJson.EncodeFrame(
            MsgType.AttachReady,
            new AttachReadyMessage(session.SessionId, req.Channel),
            ProtocolJsonContext.Default.AttachReadyMessage);

        await SendFrameAsync(socket, readyFrame, ct);

        // Blind transparent relay: forward bytes without parsing payloads.
        WebSocket peer = req.Role == SessionRole.Caller ? ready.Callee : ready.Caller;
        await BlindRelayLoopAsync(socket, peer, session, ct);
    }

    private async Task BlindRelayLoopAsync(WebSocket source, WebSocket target, ActiveSession session, CancellationToken ct) {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try {
            while (source.State == WebSocketState.Open && target.State == WebSocketState.Open && !ct.IsCancellationRequested) {
                var result = await source.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) {
                    break;
                }

                if (result.MessageType != WebSocketMessageType.Binary) {
                    break;
                }

                await target.SendAsync(buffer.AsMemory(0, result.Count), WebSocketMessageType.Binary, result.EndOfMessage, ct);
                _sessions.AddRelayedBytes(session, result.Count);
            }
        } finally {
            ArrayPool<byte>.Shared.Return(buffer);
            await SessionRegistry.SafeCloseAsync(target, "Peer data channel closed");
        }
    }

    private async Task SendVersionMismatchAndCloseAsync(WebSocket socket, IPAddress? remoteIp, byte clientVersion, CancellationToken ct) {
        await SendFrameAsync(socket, ProtocolJson.EncodeFrame(
            MsgType.VersionMismatch,
            new VersionMismatchMessage(clientVersion, ProtocolConstants.CurrentVersion, "版本不匹配，请更新客户端或服务端"),
            ProtocolJsonContext.Default.VersionMismatchMessage), ct);
        _ipBan.RecordFailure(remoteIp, $"版本不匹配 (client={clientVersion})", isVersionMismatch: true);
        await SessionRegistry.SafeCloseAsync(socket, "Version mismatch");
    }

    private async Task SendFrameAsync(WebSocket socket, byte[] frame, CancellationToken ct) {
        if (!_sendLocks.TryGetValue(socket, out var sem)) {
            return;
        }

        await sem.WaitAsync(ct);
        try {
            if (socket.State == WebSocketState.Open) {
                await socket.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct);
            }
        } finally {
            sem.Release();
        }
    }

    private static async Task<byte[]?> ReceiveWholeBinaryMessageAsync(WebSocket socket, int maxBytes, CancellationToken ct) {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(4096);
        try {
            using var ms = new MemoryStream();
            while (true) {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) {
                    return null;
                }

                if (result.MessageType != WebSocketMessageType.Binary) {
                    throw new ProtocolViolationException("收到非 Binary WebSocket 消息");
                }

                if (ms.Length + result.Count > maxBytes) {
                    throw new ProtocolViolationException("消息超过最大长度限制");
                }

                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage) {
                    return ms.ToArray();
                }
            }
        } finally {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
