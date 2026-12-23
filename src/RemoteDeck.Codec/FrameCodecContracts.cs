using System.Buffers.Binary;

namespace RemoteDeck.Codec;

public enum TileEncoding : byte {
    RawBgra = 0,
    Qoi = 1,
    WebpLossless = 2,
    Jpeg = 3
}

public readonly record struct TileRect(int X, int Y, int Width, int Height);

public readonly record struct EncodedTile(
    int X,
    int Y,
    int Width,
    int Height,
    TileEncoding Encoding,
    byte[] Data,
    bool IsLosslessRefresh);

public sealed record EncodedFrameBatch(
    int FrameWidth,
    int FrameHeight,
    IReadOnlyList<EncodedTile> Tiles,
    TileEncoding DominantEncoding,
    long TimestampMs) {

    public byte[] Serialize() {
        int total = 12; // width(4) + height(4) + tileCount(4)
        foreach (var t in Tiles) {
            total += 14 + t.Data.Length; // x(2) + y(2) + w(2) + h(2) + enc(1) + flags(1) + len(4)
        }

        byte[] output = new byte[total];
        var span = output.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(0, 4), FrameWidth);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), FrameHeight);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8, 4), Tiles.Count);

        int offset = 12;
        foreach (var t in Tiles) {
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset, 2), (ushort)t.X);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset + 2, 2), (ushort)t.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset + 4, 2), (ushort)t.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(offset + 6, 2), (ushort)t.Height);
            span[offset + 8] = (byte)t.Encoding;
            span[offset + 9] = t.IsLosslessRefresh ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(offset + 10, 4), (uint)t.Data.Length);
            t.Data.CopyTo(span.Slice(offset + 14, t.Data.Length));
            offset += 14 + t.Data.Length;
        }

        return output;
    }

    public static EncodedFrameBatch Deserialize(ReadOnlySpan<byte> data) {
        if (data.Length < 12) {
            throw new InvalidDataException("Frame batch payload too short.");
        }

        int fw = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(0, 4));
        int fh = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4));
        int count = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8, 4));
        if (count < 0 || count > 10000) {
            throw new InvalidDataException("Invalid tile count.");
        }

        var tiles = new List<EncodedTile>(count);
        int offset = 12;
        var dominant = TileEncoding.Qoi;

        for (int i = 0; i < count; i++) {
            if (offset + 14 > data.Length) {
                throw new InvalidDataException("Truncated tile header.");
            }

            int x = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2));
            int y = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 2, 2));
            int w = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 4, 2));
            int h = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 6, 2));
            var enc = (TileEncoding)data[offset + 8];
            bool isRefresh = data[offset + 9] != 0;
            int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset + 10, 4));
            offset += 14;

            if (len < 0 || offset + len > data.Length) {
                throw new InvalidDataException("Truncated tile payload.");
            }

            byte[] payload = data.Slice(offset, len).ToArray();
            offset += len;

            tiles.Add(new EncodedTile(x, y, w, h, enc, payload, isRefresh));
            dominant = enc;
        }

        return new EncodedFrameBatch(fw, fh, tiles, dominant, Environment.TickCount64);
    }
}

public interface IFrameCodec {
    EncodedFrameBatch Encode(ReadOnlySpan<byte> bgraFrame, int width, int height, int stride, long nowMs, int jpegQuality = 72);
    void Reset();
}
