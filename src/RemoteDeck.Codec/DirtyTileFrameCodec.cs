namespace RemoteDeck.Codec;

/// <summary>
/// Dual-buffer 64x64 dirty-tile differ with automatic JPEG switch for large motion
/// and 300ms static lossless refresh (QOI/WebP) for crisp text clarity.
/// </summary>
public sealed class DirtyTileFrameCodec : IFrameCodec {
    public const int DefaultTileSize = 64;
    public const long DefaultLosslessRefreshDelayMs = 300;

    private readonly int _tileSize;
    private readonly long _losslessRefreshDelayMs;
    private readonly double _jpegAreaRatioThreshold;
    private readonly Func<ReadOnlySpan<byte>, int, int, int, byte[]>? _qoiEncoder;
    private readonly Func<ReadOnlySpan<byte>, int, int, int, int, byte[]>? _jpegEncoder;

    private byte[]? _previousFrame;
    private int _prevWidth;
    private int _prevHeight;
    private readonly Dictionary<(int Tx, int Ty), long> _lossyTileSinceMs = new();

    public DirtyTileFrameCodec(
        int tileSize = DefaultTileSize,
        long losslessRefreshDelayMs = DefaultLosslessRefreshDelayMs,
        double jpegAreaRatioThreshold = 0.25,
        Func<ReadOnlySpan<byte>, int, int, int, byte[]>? qoiEncoder = null,
        Func<ReadOnlySpan<byte>, int, int, int, int, byte[]>? jpegEncoder = null) {

        _tileSize = tileSize;
        _losslessRefreshDelayMs = losslessRefreshDelayMs;
        _jpegAreaRatioThreshold = jpegAreaRatioThreshold;
        _qoiEncoder = qoiEncoder;
        _jpegEncoder = jpegEncoder;
    }

    public EncodedFrameBatch Encode(
        ReadOnlySpan<byte> bgraFrame,
        int width,
        int height,
        int stride,
        long nowMs,
        int jpegQuality = 72) {

        int requiredBytes = width * height * 4;
        bool fullFrame = _previousFrame is null || _prevWidth != width || _prevHeight != height;
        if (fullFrame) {
            _previousFrame = new byte[requiredBytes];
            _prevWidth = width;
            _prevHeight = height;
            _lossyTileSinceMs.Clear();
        }

        int tilesX = (width + _tileSize - 1) / _tileSize;
        int tilesY = (height + _tileSize - 1) / _tileSize;
        int totalTiles = tilesX * tilesY;

        var dirtyCoords = new List<(int Tx, int Ty)>();

        for (int ty = 0; ty < tilesY; ty++) {
            for (int tx = 0; tx < tilesX; tx++) {
                int x = tx * _tileSize;
                int y = ty * _tileSize;
                int tw = Math.Min(_tileSize, width - x);
                int th = Math.Min(_tileSize, height - y);

                if (fullFrame || IsTileDirty(bgraFrame, _previousFrame!, x, y, tw, th, stride, width * 4)) {
                    dirtyCoords.Add((tx, ty));
                }
            }
        }

        var encodedTiles = new List<EncodedTile>();
        double dirtyRatio = totalTiles == 0 ? 0 : (double)dirtyCoords.Count / totalTiles;
        bool useJpeg = dirtyCoords.Count > 0 && dirtyRatio > _jpegAreaRatioThreshold;
        var dominant = useJpeg ? TileEncoding.Jpeg : TileEncoding.Qoi;

        // Encode changed tiles.
        foreach (var (tx, ty) in dirtyCoords) {
            int x = tx * _tileSize;
            int y = ty * _tileSize;
            int tw = Math.Min(_tileSize, width - x);
            int th = Math.Min(_tileSize, height - y);

            byte[] tilePixels = ExtractTile(bgraFrame, x, y, tw, th, stride);
            CopyTileIntoBuffer(tilePixels, _previousFrame!, x, y, tw, th, width * 4);

            TileEncoding enc;
            byte[] payload;
            if (useJpeg && _jpegEncoder is not null) {
                enc = TileEncoding.Jpeg;
                payload = _jpegEncoder(tilePixels, tw, th, tw * 4, jpegQuality);
                _lossyTileSinceMs[(tx, ty)] = nowMs;
            } else if (useJpeg && _jpegEncoder is null) {
                // When no external JPEG delegate is supplied, still mark lossy mode for state-machine fidelity.
                enc = TileEncoding.Jpeg;
                payload = _qoiEncoder is not null ? _qoiEncoder(tilePixels, tw, th, tw * 4) : tilePixels;
                _lossyTileSinceMs[(tx, ty)] = nowMs;
            } else {
                enc = TileEncoding.Qoi;
                payload = _qoiEncoder is not null ? _qoiEncoder(tilePixels, tw, th, tw * 4) : tilePixels;
                _lossyTileSinceMs.Remove((tx, ty));
            }

            encodedTiles.Add(new EncodedTile(x, y, tw, th, enc, payload, IsLosslessRefresh: false));
        }

        // Static 300ms lossless refresh for tiles previously sent as JPEG.
        var toRefresh = new List<(int Tx, int Ty)>();
        foreach (var kv in _lossyTileSinceMs) {
            if (nowMs - kv.Value >= _losslessRefreshDelayMs && !dirtyCoords.Contains(kv.Key)) {
                toRefresh.Add(kv.Key);
            }
        }

        foreach (var (tx, ty) in toRefresh) {
            _lossyTileSinceMs.Remove((tx, ty));
            int x = tx * _tileSize;
            int y = ty * _tileSize;
            int tw = Math.Min(_tileSize, width - x);
            int th = Math.Min(_tileSize, height - y);

            byte[] tilePixels = ExtractTile(bgraFrame, x, y, tw, th, stride);
            byte[] payload = _qoiEncoder is not null ? _qoiEncoder(tilePixels, tw, th, tw * 4) : tilePixels;
            encodedTiles.Add(new EncodedTile(x, y, tw, th, TileEncoding.Qoi, payload, IsLosslessRefresh: true));
            if (dirtyCoords.Count == 0) {
                dominant = TileEncoding.Qoi;
            }
        }

        return new EncodedFrameBatch(width, height, encodedTiles, dominant, nowMs);
    }

    public void Reset() {
        _previousFrame = null;
        _prevWidth = 0;
        _prevHeight = 0;
        _lossyTileSinceMs.Clear();
    }

    private static bool IsTileDirty(
        ReadOnlySpan<byte> current,
        ReadOnlySpan<byte> previous,
        int x,
        int y,
        int tw,
        int th,
        int curStride,
        int prevStride) {

        int rowBytes = tw * 4;
        for (int row = 0; row < th; row++) {
            var curRow = current.Slice((y + row) * curStride + x * 4, rowBytes);
            var prevRow = previous.Slice((y + row) * prevStride + x * 4, rowBytes);
            if (!curRow.SequenceEqual(prevRow)) {
                return true;
            }
        }

        return false;
    }

    private static byte[] ExtractTile(ReadOnlySpan<byte> source, int x, int y, int tw, int th, int stride) {
        int rowBytes = tw * 4;
        byte[] result = new byte[rowBytes * th];
        for (int row = 0; row < th; row++) {
            source.Slice((y + row) * stride + x * 4, rowBytes).CopyTo(result.AsSpan(row * rowBytes, rowBytes));
        }

        return result;
    }

    private static void CopyTileIntoBuffer(byte[] tile, byte[] dest, int x, int y, int tw, int th, int destStride) {
        int rowBytes = tw * 4;
        for (int row = 0; row < th; row++) {
            tile.AsSpan(row * rowBytes, rowBytes).CopyTo(dest.AsSpan((y + row) * destStride + x * 4, rowBytes));
        }
    }
}
