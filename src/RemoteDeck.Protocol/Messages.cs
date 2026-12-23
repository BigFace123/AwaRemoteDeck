using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace RemoteDeck.Protocol;

public sealed record ErrorMessage(string Code, string Message);

public sealed record VersionMismatchMessage(byte ClientVersion, byte ServerVersion, string Message);

public sealed record PairRequestMessage(byte ProtocolVersion, string? HostName = null);

public sealed record PairIssuedMessage(string PairCode, long ExpiresAtUnixSeconds, int TtlSeconds);

public sealed record AssistRequestMessage(byte ProtocolVersion, string PairCode, string? ControllerName = null);

public sealed record AssistIncomingMessage(string RequestId, string ControllerName, string? SourceHint = null);

public sealed record AssistApprovedMessage(
    string RequestId,
    bool AllowControl,
    bool AllowFileTransfer);

public sealed record AssistDeniedMessage(string RequestId, string Reason);

public sealed record SessionReadyMessage(
    string SessionId,
    SessionRole Role,
    string RoleTokenBase64,
    int TokenTtlSeconds,
    bool AllowControl,
    bool AllowFileTransfer,
    string? PeerName = null);

public sealed record AttachDataMessage(
    byte ProtocolVersion,
    string SessionId,
    SessionRole Role,
    ChannelType Channel,
    string RoleTokenBase64);

public sealed record AttachReadyMessage(
    string SessionId,
    ChannelType Channel);

public sealed record DisconnectMessage(string Reason);

public sealed record DisplayInfo(int Index, string Name, int Width, int Height, bool IsPrimary);

public sealed record DisplayListMessage(IReadOnlyList<DisplayInfo> Displays, int ActiveIndex);

public sealed record SelectDisplayMessage(int DisplayIndex);

public sealed record MouseInputMessage(
    double NormalizedX,
    double NormalizedY,
    string Kind, // move, down, up, wheel
    int Button = 0,
    int WheelDeltaX = 0,
    int WheelDeltaY = 0);

public sealed record KeyInputMessage(ushort ScanCode, bool IsDown, bool IsExtended = false);

public sealed record TextInputMessage(string Text);

public sealed record ClipboardTextMessage(string Text, string SourceId, long Sequence, bool Truncated = false);

public sealed record FileOfferMessage(
    string TransferId,
    string RelativePath,
    long FileSize,
    string Sha256Hex,
    bool Compressed = false);

public sealed record FileAcceptMessage(
    string TransferId,
    long StartOffset,
    string ConflictAction); // overwrite, skip, rename, resume

public sealed record FileRejectMessage(string TransferId, string Reason);

public sealed record FileCompleteMessage(string TransferId, string Sha256Hex);

public sealed record FileCancelMessage(string TransferId, string Reason);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ErrorMessage))]
[JsonSerializable(typeof(VersionMismatchMessage))]
[JsonSerializable(typeof(PairRequestMessage))]
[JsonSerializable(typeof(PairIssuedMessage))]
[JsonSerializable(typeof(AssistRequestMessage))]
[JsonSerializable(typeof(AssistIncomingMessage))]
[JsonSerializable(typeof(AssistApprovedMessage))]
[JsonSerializable(typeof(AssistDeniedMessage))]
[JsonSerializable(typeof(SessionReadyMessage))]
[JsonSerializable(typeof(AttachDataMessage))]
[JsonSerializable(typeof(AttachReadyMessage))]
[JsonSerializable(typeof(DisconnectMessage))]
[JsonSerializable(typeof(DisplayListMessage))]
[JsonSerializable(typeof(SelectDisplayMessage))]
[JsonSerializable(typeof(MouseInputMessage))]
[JsonSerializable(typeof(KeyInputMessage))]
[JsonSerializable(typeof(TextInputMessage))]
[JsonSerializable(typeof(ClipboardTextMessage))]
[JsonSerializable(typeof(FileOfferMessage))]
[JsonSerializable(typeof(FileAcceptMessage))]
[JsonSerializable(typeof(FileRejectMessage))]
[JsonSerializable(typeof(FileCompleteMessage))]
[JsonSerializable(typeof(FileCancelMessage))]
public partial class ProtocolJsonContext : JsonSerializerContext;

public static class ProtocolJson {
    public static byte[] EncodeFrame<T>(MsgType type, T message, JsonTypeInfo<T> typeInfo) {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, typeInfo);
        return FrameHeader.Encode(type, payload);
    }

    public static T? DecodePayload<T>(ReadOnlySpan<byte> payload, JsonTypeInfo<T> typeInfo) {
        return JsonSerializer.Deserialize(payload, typeInfo);
    }

    public static bool TryDecodePayload<T>(ReadOnlySpan<byte> payload, JsonTypeInfo<T> typeInfo, out T? result) {
        try {
            result = JsonSerializer.Deserialize(payload, typeInfo);
            return result is not null;
        } catch (JsonException) {
            result = default;
            return false;
        }
    }
}
