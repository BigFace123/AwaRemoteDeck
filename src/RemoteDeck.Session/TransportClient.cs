using System.Net.WebSockets;
using RemoteDeck.Protocol;

namespace RemoteDeck.Session;

public interface ITransportClient : IAsyncDisposable {
    bool IsConnected { get; }
    Task ConnectAsync(Uri serverUri, CancellationToken ct = default);
    Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default);
    Task<byte[]?> ReceiveFrameAsync(int maxBytes, CancellationToken ct = default);
    Task CloseAsync(string reason, CancellationToken ct = default);
}

public interface IRemoteFrameSink {
    void OnFrameBatchReceived(byte[] serializedBatch, int frameWidth, int frameHeight, string dominantEncoding);
}

public sealed class WebSocketTransportClient : ITransportClient {
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;

    public bool IsConnected => _socket?.State == WebSocketState.Open;

    public async Task ConnectAsync(Uri serverUri, CancellationToken ct = default) {
        _socket = new ClientWebSocket();
        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
        await _socket.ConnectAsync(serverUri, ct);
    }

    public async Task SendFrameAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default) {
        if (_socket is null || _socket.State != WebSocketState.Open) {
            return;
        }

        await _sendLock.WaitAsync(ct);
        try {
            if (_socket.State == WebSocketState.Open) {
                await _socket.SendAsync(frame, WebSocketMessageType.Binary, endOfMessage: true, ct);
            }
        } finally {
            _sendLock.Release();
        }
    }

    public async Task<byte[]?> ReceiveFrameAsync(int maxBytes, CancellationToken ct = default) {
        if (_socket is null || _socket.State != WebSocketState.Open) {
            return null;
        }

        byte[] buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true) {
            var result = await _socket.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) {
                return null;
            }

            if (result.MessageType != WebSocketMessageType.Binary) {
                throw new InvalidDataException("Expected binary WebSocket message.");
            }

            if (ms.Length + result.Count > maxBytes) {
                throw new InvalidDataException("Frame exceeds max allowed bytes.");
            }

            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) {
                return ms.ToArray();
            }
        }
    }

    public async Task CloseAsync(string reason, CancellationToken ct = default) {
        if (_socket is null) {
            return;
        }

        try {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived) {
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, ct);
            }
        } catch {
            _socket.Abort();
        }
    }

    public ValueTask DisposeAsync() {
        _socket?.Dispose();
        _socket = null;
        _sendLock.Dispose();
        return ValueTask.CompletedTask;
    }
}
