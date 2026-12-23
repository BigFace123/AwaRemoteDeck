using RemoteDeck.Protocol;

namespace RemoteDeck.Capture;

public sealed record CapturedFrame(
    byte[] BgraPixels,
    int Width,
    int Height,
    int Stride,
    long TimestampMs,
    int DisplayIndex);

public interface IScreenCapture : IDisposable {
    string BackendName { get; }
    IReadOnlyList<DisplayInfo> GetDisplays();
    bool TrySelectDisplay(int displayIndex);
    CapturedFrame CaptureFrame();
}

/// <summary>
/// Built-in synthetic screen capture source (scrolling color blocks + high-contrast bands)
/// for headless / permission-free end-to-end verification.
/// </summary>
public sealed class SyntheticScreenCapture : IScreenCapture {
    private readonly int _width;
    private readonly int _height;
    private readonly byte[] _buffer;
    private int _tick;
    private int _activeDisplay;

    public string BackendName => "SyntheticTestSource";

    public SyntheticScreenCapture(int width = 1280, int height = 720) {
        _width = width;
        _height = height;
        _buffer = new byte[width * height * 4];
    }

    public IReadOnlyList<DisplayInfo> GetDisplays() => [
        new DisplayInfo(0, "Synthetic Display 1", _width, _height, true)
    ];

    public bool TrySelectDisplay(int displayIndex) {
        if (displayIndex != 0) {
            return false;
        }

        _activeDisplay = displayIndex;
        return true;
    }

    public CapturedFrame CaptureFrame() {
        int stride = _width * 4;
        int offsetX = (_tick * 8) % _width;
        _tick++;

        for (int y = 0; y < _height; y++) {
            int rowStart = y * stride;
            bool inBand = (y / 48) % 2 == 0;
            for (int x = 0; x < _width; x++) {
                int i = rowStart + x * 4;
                int dist = Math.Abs(x - offsetX);
                if (dist < 40) {
                    // Moving bright accent bar.
                    _buffer[i] = 246;
                    _buffer[i + 1] = 130;
                    _buffer[i + 2] = 59;
                    _buffer[i + 3] = 255;
                } else if (inBand) {
                    _buffer[i] = 38;
                    _buffer[i + 1] = 32;
                    _buffer[i + 2] = 28;
                    _buffer[i + 3] = 255;
                } else {
                    _buffer[i] = 26;
                    _buffer[i + 1] = 22;
                    _buffer[i + 2] = 19;
                    _buffer[i + 3] = 255;
                }
            }
        }

        return new CapturedFrame(_buffer, _width, _height, stride, Environment.TickCount64, _activeDisplay);
    }

    public void Dispose() {
    }
}
