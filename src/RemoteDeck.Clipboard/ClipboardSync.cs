using System.Text;
using RemoteDeck.Protocol;

namespace RemoteDeck.Clipboard;

public interface IClipboardSync {
    string LocalSourceId { get; }
    ClipboardTextMessage CreateOutboundMessage(string text);
    bool ShouldApplyInbound(ClipboardTextMessage message, bool canWriteRemote, out string sanitizedText, out bool wasTruncated);
}

/// <summary>
/// Plain-text UTF-8 clipboard sync policy with 1 MiB byte cap and source/sequence anti-loop guard.
/// </summary>
public sealed class PlainTextClipboardSync : IClipboardSync {
    private readonly int _maxBytes;
    private long _outboundSeq;
    private readonly Dictionary<string, long> _lastSeenBySource = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public string LocalSourceId { get; }

    public PlainTextClipboardSync(string? localSourceId = null, int maxBytes = ProtocolConstants.MaxClipboardBytes) {
        LocalSourceId = string.IsNullOrWhiteSpace(localSourceId) ? Guid.NewGuid().ToString("N") : localSourceId;
        _maxBytes = Math.Clamp(maxBytes, 1024, ProtocolConstants.MaxClipboardBytes);
    }

    public ClipboardTextMessage CreateOutboundMessage(string text) {
        string safe = TruncateUtf8(text ?? string.Empty, _maxBytes, out bool truncated);
        long seq = Interlocked.Increment(ref _outboundSeq);
        return new ClipboardTextMessage(safe, LocalSourceId, seq, truncated);
    }

    public bool ShouldApplyInbound(
        ClipboardTextMessage message,
        bool canWriteRemote,
        out string sanitizedText,
        out bool wasTruncated) {

        sanitizedText = string.Empty;
        wasTruncated = false;

        if (!canWriteRemote || message is null) {
            return false;
        }

        if (string.Equals(message.SourceId, LocalSourceId, StringComparison.Ordinal)) {
            return false;
        }

        lock (_sync) {
            if (_lastSeenBySource.TryGetValue(message.SourceId, out long lastSeq) && message.Sequence <= lastSeq) {
                return false;
            }

            _lastSeenBySource[message.SourceId] = message.Sequence;
        }

        sanitizedText = TruncateUtf8(message.Text ?? string.Empty, _maxBytes, out wasTruncated);
        return true;
    }

    private static string TruncateUtf8(string input, int maxBytes, out bool truncated) {
        truncated = false;
        if (Encoding.UTF8.GetByteCount(input) <= maxBytes) {
            return input;
        }

        truncated = true;
        int bytes = 0;
        int chars = 0;
        foreach (var rune in input.EnumerateRunes()) {
            int runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > maxBytes) {
                break;
            }

            bytes += runeBytes;
            chars += rune.Utf16SequenceLength;
        }

        return input[..chars];
    }
}
