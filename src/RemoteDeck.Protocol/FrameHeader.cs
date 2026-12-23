using System.Buffers.Binary;

namespace RemoteDeck.Protocol;

public static class ProtocolConstants {
    public const byte Magic0 = 0x52; // 'R'
    public const byte Magic1 = 0x44; // 'D'
    public const byte CurrentVersion = 1;
    public const int HeaderSize = 10;

    public const int MaxControlPayloadBytes = 64 * 1024;           // 64 KiB
    public const int MaxFileChunkPayloadBytes = 2 * 1024 * 1024;   // 2 MiB
    public const int MaxFramePayloadBytes = 16 * 1024 * 1024;      // 16 MiB
    public const int MaxClipboardBytes = 1024 * 1024;              // 1 MiB
    public const int RoleTokenLength = 32;
}

public enum MsgType : byte {
    // Control & pairing (0x01 - 0x2F)
    Error = 0x01,
    VersionMismatch = 0x02,
    Ping = 0x03,
    Pong = 0x04,
    Disconnect = 0x05,

    PairRequest = 0x10,
    PairIssued = 0x11,
    PairRejected = 0x12,
    PairRefresh = 0x13,

    AssistRequest = 0x20,
    AssistIncoming = 0x21,
    AssistApproved = 0x22,
    AssistDenied = 0x23,
    SessionReady = 0x24,
    AttachData = 0x25,
    AttachReady = 0x26,

    // Remote desktop channel (0x30 - 0x4F)
    FrameUpdate = 0x30,
    DisplayList = 0x31,
    SelectDisplay = 0x32,
    InputMouse = 0x33,
    InputKey = 0x34,
    InputText = 0x35,
    InputReleaseAll = 0x36,
    CursorShape = 0x37,
    ClipboardText = 0x38,

    // File transfer channel (0x50 - 0x6F)
    FileOffer = 0x50,
    FileAccept = 0x51,
    FileReject = 0x52,
    FileChunk = 0x53,
    FileComplete = 0x54,
    FileCancel = 0x55,
    FilePause = 0x56,
    FileResume = 0x57,
    FileError = 0x58
}

[Flags]
public enum FrameFlags : byte {
    None = 0,
    Compressed = 1 << 0,
    LosslessRefresh = 1 << 1,
    KeyFrame = 1 << 2
}

public enum SessionRole : byte {
    Caller = 1,
    Callee = 2
}

public enum ChannelType : byte {
    RemoteDesktop = 1,
    FileTransfer = 2
}

public enum FrameParseError {
    None = 0,
    TooShort,
    InvalidMagic,
    UnsupportedVersion,
    UnknownMsgType,
    LengthMismatch,
    PayloadTooLarge
}

public readonly record struct FrameHeader(
    byte Version,
    MsgType Type,
    FrameFlags Flags,
    byte Reserved,
    uint PayloadLength) {

    public static int GetMaxPayloadBytes(MsgType type) => type switch {
        MsgType.FrameUpdate => ProtocolConstants.MaxFramePayloadBytes,
        MsgType.FileChunk => ProtocolConstants.MaxFileChunkPayloadBytes,
        MsgType.ClipboardText => ProtocolConstants.MaxClipboardBytes + 4096,
        _ => ProtocolConstants.MaxControlPayloadBytes
    };

    public static bool IsDefinedMsgType(byte rawType) => Enum.IsDefined((MsgType)rawType);

    public static void Write(Span<byte> destination, MsgType type, uint payloadLength, FrameFlags flags = FrameFlags.None, byte version = ProtocolConstants.CurrentVersion) {
        if (destination.Length < ProtocolConstants.HeaderSize) {
            throw new ArgumentException("Destination buffer is smaller than header size.", nameof(destination));
        }

        destination[0] = ProtocolConstants.Magic0;
        destination[1] = ProtocolConstants.Magic1;
        destination[2] = version;
        destination[3] = (byte)type;
        destination[4] = (byte)flags;
        destination[5] = 0;
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(6, 4), payloadLength);
    }

    public static FrameParseError TryParse(
        ReadOnlySpan<byte> message,
        out FrameHeader header,
        out ReadOnlySpan<byte> payload,
        bool allowVersionMismatch = false) {

        header = default;
        payload = default;

        if (message.Length < ProtocolConstants.HeaderSize) {
            return FrameParseError.TooShort;
        }

        if (message[0] != ProtocolConstants.Magic0 || message[1] != ProtocolConstants.Magic1) {
            return FrameParseError.InvalidMagic;
        }

        byte version = message[2];
        byte rawType = message[3];
        var flags = (FrameFlags)message[4];
        byte reserved = message[5];
        uint payloadLen = BinaryPrimitives.ReadUInt32LittleEndian(message.Slice(6, 4));

        header = new FrameHeader(version, (MsgType)rawType, flags, reserved, payloadLen);

        if (!allowVersionMismatch && version != ProtocolConstants.CurrentVersion) {
            return FrameParseError.UnsupportedVersion;
        }

        if (!IsDefinedMsgType(rawType)) {
            return FrameParseError.UnknownMsgType;
        }

        int maxPayload = GetMaxPayloadBytes((MsgType)rawType);
        if (payloadLen > (uint)maxPayload) {
            return FrameParseError.PayloadTooLarge;
        }

        int remaining = message.Length - ProtocolConstants.HeaderSize;
        if (payloadLen != (uint)remaining) {
            return FrameParseError.LengthMismatch;
        }

        if (!allowVersionMismatch && version != ProtocolConstants.CurrentVersion) {
            return FrameParseError.UnsupportedVersion;
        }

        payload = message.Slice(ProtocolConstants.HeaderSize, remaining);
        return FrameParseError.None;
    }

    public static byte[] Encode(MsgType type, ReadOnlySpan<byte> payload, FrameFlags flags = FrameFlags.None, byte version = ProtocolConstants.CurrentVersion) {
        int maxPayload = GetMaxPayloadBytes(type);
        if (payload.Length > maxPayload) {
            throw new ArgumentOutOfRangeException(nameof(payload), $"Payload size {payload.Length} exceeds limit {maxPayload} for {type}.");
        }

        byte[] buffer = new byte[ProtocolConstants.HeaderSize + payload.Length];
        Write(buffer, type, (uint)payload.Length, flags, version);
        payload.CopyTo(buffer.AsSpan(ProtocolConstants.HeaderSize));
        return buffer;
    }
}
