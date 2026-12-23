using RemoteDeck.Codec;
using Xunit;

namespace RemoteDeck.Codec.Tests;

public sealed class DirtyTileFrameCodecTests {
    [Fact]
    public void Codec_DetectsDirtyTileAndTriggers300msLosslessRefresh() {
        var codec = new DirtyTileFrameCodec(tileSize: 64, losslessRefreshDelayMs: 300, jpegAreaRatioThreshold: 0.25);
        int w = 128;
        int h = 128;
        int stride = w * 4;
        byte[] frame = new byte[stride * h];

        // First frame sends all 4 tiles (>= threshold => JPEG).
        var b1 = codec.Encode(frame, w, h, stride, nowMs: 100);
        Assert.Equal(4, b1.Tiles.Count);
        Assert.Equal(TileEncoding.Jpeg, b1.DominantEncoding);

        // Identical frame after 100ms sends zero tiles.
        var b2 = codec.Encode(frame, w, h, stride, nowMs: 200);
        Assert.Empty(b2.Tiles);

        // After 300ms static, emits lossless refresh tiles.
        var b3 = codec.Encode(frame, w, h, stride, nowMs: 450);
        Assert.Equal(4, b3.Tiles.Count);
        Assert.All(b3.Tiles, t => {
            Assert.True(t.IsLosslessRefresh);
            Assert.Equal(TileEncoding.Qoi, t.Encoding);
        });

        // Modify a single pixel in top-left tile -> only 1 dirty QOI tile.
        frame[0] = 255;
        var b4 = codec.Encode(frame, w, h, stride, nowMs: 500);
        Assert.Single(b4.Tiles);
        Assert.Equal(0, b4.Tiles[0].X);
        Assert.Equal(0, b4.Tiles[0].Y);
        Assert.Equal(TileEncoding.Qoi, b4.Tiles[0].Encoding);

        // Serialization roundtrip.
        byte[] bytes = b4.Serialize();
        var roundtrip = EncodedFrameBatch.Deserialize(bytes);
        Assert.Equal(w, roundtrip.FrameWidth);
        Assert.Equal(h, roundtrip.FrameHeight);
        Assert.Single(roundtrip.Tiles);
    }
}
