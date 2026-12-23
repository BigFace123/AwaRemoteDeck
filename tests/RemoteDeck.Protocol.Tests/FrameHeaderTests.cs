using RemoteDeck.Protocol;
using Xunit;

namespace RemoteDeck.Protocol.Tests;

public sealed class FrameHeaderTests {
    [Fact]
    public void EncodeAndParse_RoundTripsPayload() {
        var msg = new PairRequestMessage(ProtocolConstants.CurrentVersion, "TestHost");
        byte[] frame = ProtocolJson.EncodeFrame(MsgType.PairRequest, msg, ProtocolJsonContext.Default.PairRequestMessage);

        var err = FrameHeader.TryParse(frame, out var header, out var payload);
        Assert.Equal(FrameParseError.None, err);
        Assert.Equal(ProtocolConstants.CurrentVersion, header.Version);
        Assert.Equal(MsgType.PairRequest, header.Type);

        var decoded = ProtocolJson.DecodePayload(payload, ProtocolJsonContext.Default.PairRequestMessage);
        Assert.NotNull(decoded);
        Assert.Equal("TestHost", decoded.HostName);
    }

    [Fact]
    public void TryParse_RejectsInvalidMagic() {
        byte[] bad = [0x00, 0x00, 1, (byte)MsgType.Ping, 0, 0, 0, 0, 0, 0];
        Assert.Equal(FrameParseError.InvalidMagic, FrameHeader.TryParse(bad, out _, out _));
    }

    [Fact]
    public void TryParse_RejectsLengthMismatch() {
        byte[] bad = FrameHeader.Encode(MsgType.Ping, ReadOnlySpan<byte>.Empty);
        bad[6] = 4; // claim 4 payload bytes when 0 exist
        Assert.Equal(FrameParseError.LengthMismatch, FrameHeader.TryParse(bad, out _, out _));
    }

    [Fact]
    public void TryParse_RejectsOversizedControlPayload() {
        byte[] bad = new byte[ProtocolConstants.HeaderSize];
        FrameHeader.Write(bad, MsgType.PairRequest, (uint)(ProtocolConstants.MaxControlPayloadBytes + 1));
        Assert.Equal(FrameParseError.PayloadTooLarge, FrameHeader.TryParse(bad, out _, out _));
    }

    [Fact]
    public void TryParse_DetectsUnsupportedVersion() {
        byte[] bad = FrameHeader.Encode(MsgType.Ping, ReadOnlySpan<byte>.Empty, version: 99);
        Assert.Equal(FrameParseError.UnsupportedVersion, FrameHeader.TryParse(bad, out var hdr, out _));
        Assert.Equal((byte)99, hdr.Version);
    }
}
