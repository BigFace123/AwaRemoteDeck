using RemoteDeck.Protocol;

namespace RemoteDeck.Input;

public interface IInputInjector : IDisposable {
    string BackendName { get; }
    bool IsPermissionGranted { get; }
    string? RestoreToken { get; }

    void InjectMouse(MouseInputMessage msg, int displayWidth, int displayHeight);
    void InjectKey(KeyInputMessage msg);
    void InjectText(TextInputMessage msg);
    void ReleaseAllPendingKeys();
}

/// <summary>
/// Tracks pressed scancodes so focus loss or disconnect always releases every held key.
/// Used directly as a safe fallback on platforms without injection permission (e.g. Wayland without portal).
/// </summary>
public sealed class TrackingNoOpInputInjector : IInputInjector {
    private readonly HashSet<ushort> _heldKeys = [];
    private readonly object _sync = new();

    public string BackendName => "NoOpFallback";
    public bool IsPermissionGranted => false;
    public string? RestoreToken => null;

    public int HeldKeyCount {
        get {
            lock (_sync) {
                return _heldKeys.Count;
            }
        }
    }

    public void InjectMouse(MouseInputMessage msg, int displayWidth, int displayHeight) {
    }

    public void InjectKey(KeyInputMessage msg) {
        lock (_sync) {
            if (msg.IsDown) {
                _heldKeys.Add(msg.ScanCode);
            } else {
                _heldKeys.Remove(msg.ScanCode);
            }
        }
    }

    public void InjectText(TextInputMessage msg) {
    }

    public void ReleaseAllPendingKeys() {
        lock (_sync) {
            _heldKeys.Clear();
        }
    }

    public void Dispose() => ReleaseAllPendingKeys();
}

public sealed class WaylandPortalState {
    public string? RestoreToken { get; set; }
    public bool IsWaylandSession =>
        OperatingSystem.IsLinux() &&
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);
}
