namespace RemoteDeck.Session;

/// <summary>
/// Global shared token-bucket rate limiter with desktop-first priority
/// and configurable starvation-prevention reserve for file transfers.
/// </summary>
public sealed class SharedTokenBucketRateLimiter {
    private readonly object _sync = new();
    private double _capacityBytes;
    private double _bytesPerSecond;
    private double _tokens;
    private double _fileMinShareRatio;
    private long _lastTimestampMs;
    private double _fileReservedTokens;

    public SharedTokenBucketRateLimiter(int bandwidthKbps = 16000, int fileMinSharePercent = 15) {
        UpdatePolicy(bandwidthKbps, fileMinSharePercent);
        _lastTimestampMs = Environment.TickCount64;
    }

    public void UpdatePolicy(int bandwidthKbps, int fileMinSharePercent) {
        lock (_sync) {
            _bytesPerSecond = Math.Max(256, bandwidthKbps) * 1000.0 / 8.0;
            _capacityBytes = Math.Max(64 * 1024, _bytesPerSecond * 0.5);
            _fileMinShareRatio = Math.Clamp(fileMinSharePercent, 5, 50) / 100.0;
            _tokens = Math.Min(_tokens == 0 ? _capacityBytes : _tokens, _capacityBytes);
            _fileReservedTokens = Math.Min(_fileReservedTokens, _capacityBytes * _fileMinShareRatio);
        }
    }

    public async Task AcquireDesktopAsync(int bytes, CancellationToken ct = default) {
        while (true) {
            TimeSpan wait;
            lock (_sync) {
                RefillLocked();
                double availableForDesktop = _tokens;
                if (availableForDesktop >= bytes || bytes > _capacityBytes && availableForDesktop >= _capacityBytes * 0.5) {
                    _tokens = Math.Max(0, _tokens - bytes);
                    return;
                }

                double deficit = Math.Max(1, bytes - availableForDesktop);
                wait = TimeSpan.FromSeconds(Math.Clamp(deficit / _bytesPerSecond, 0.005, 0.1));
            }

            await Task.Delay(wait, ct);
        }
    }

    public async Task AcquireFileAsync(int bytes, CancellationToken ct = default) {
        while (true) {
            TimeSpan wait;
            lock (_sync) {
                RefillLocked();
                // File transfers can use their guaranteed reserve even under desktop load,
                // or consume leftover shared capacity when desktop is idle.
                double usable = Math.Max(_fileReservedTokens, _tokens);
                if (usable >= bytes) {
                    if (_fileReservedTokens >= bytes) {
                        _fileReservedTokens -= bytes;
                    } else {
                        _fileReservedTokens = 0;
                    }

                    _tokens = Math.Max(0, _tokens - bytes);
                    return;
                }

                double deficit = Math.Max(1, bytes - usable);
                wait = TimeSpan.FromSeconds(Math.Clamp(deficit / Math.Max(1, _bytesPerSecond * _fileMinShareRatio), 0.01, 0.25));
            }

            await Task.Delay(wait, ct);
        }
    }

    private void RefillLocked() {
        long now = Environment.TickCount64;
        long elapsedMs = now - _lastTimestampMs;
        if (elapsedMs <= 0) {
            return;
        }

        _lastTimestampMs = now;
        double added = _bytesPerSecond * (elapsedMs / 1000.0);
        _tokens = Math.Min(_capacityBytes, _tokens + added);
        _fileReservedTokens = Math.Min(_capacityBytes * _fileMinShareRatio, _fileReservedTokens + added * _fileMinShareRatio);
    }
}
