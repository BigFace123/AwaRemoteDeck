using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemoteDeck.RelayServer.State;

public sealed class ServerConfig {
    public string ListenUrl { get; set; } = "http://0.0.0.0:9444";
    public List<string> KnownProxies { get; set; } = ["127.0.0.1", "::1"];
    public List<string> IpAllowList { get; set; } = [];
    public bool AllowNewPairCodes { get; set; } = true;
    public int GlobalBandwidthKbps { get; set; } = 16000;
    public int FileMinSharePercent { get; set; } = 15;
    public int PairCodeTtlSeconds { get; set; } = 300;
    public int PairCodeMaxAttempts { get; set; } = 5;
    public int RoleTokenTtlSeconds { get; set; } = 30;
    public int UnauthFirstFrameTimeoutSeconds { get; set; } = 5;
    public int WebSocketKeepAliveSeconds { get; set; } = 25;
    public bool EnableRollingJsonlLog { get; set; } = false;
    public string JsonlLogPath { get; set; } = "audit.jsonl";
    public AdminTotpConfig AdminTotp { get; set; } = new();
    public IpBanConfig IpBan { get; set; } = new();
    public AdminLoginLimitConfig AdminLoginLimit { get; set; } = new();
}

public sealed class AdminTotpConfig {
    public string SecretBase32 { get; set; } = string.Empty;
    public string Issuer { get; set; } = "RemoteDeck";
    public string Account { get; set; } = "admin";
    public int Digits { get; set; } = 6;
    public int PeriodSeconds { get; set; } = 30;
    public int AllowedDriftSteps { get; set; } = 1;
    public bool SetupCompleted { get; set; } = false;
    public int SessionHours { get; set; } = 12;
}

public sealed class IpBanConfig {
    public int WindowSeconds { get; set; } = 60;
    public int MaxFailures { get; set; } = 5;
    public int VersionErrorMaxFailures { get; set; } = 15;
    public int[] BanTiersMinutes { get; set; } = [15, 60, 360, 1440];
    public int EscalationResetHours { get; set; } = 24;
    public int MaxConcurrentUnauthPerIp { get; set; } = 8;
    public int MaxConcurrentUnauthGlobal { get; set; } = 64;
}

public sealed class AdminLoginLimitConfig {
    public int MaxFailuresPerMinute { get; set; } = 20;
    public int CooldownSeconds { get; set; } = 300;
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ServerConfig))]
[JsonSerializable(typeof(AdminTotpConfig))]
[JsonSerializable(typeof(IpBanConfig))]
[JsonSerializable(typeof(AdminLoginLimitConfig))]
public partial class ServerConfigJsonContext : JsonSerializerContext;

public sealed class ServerConfigStore {
    private readonly object _writeLock = new();
    private ServerConfig _current;

    public string ConfigPath { get; }
    public string DataDirectory { get; }
    public string SetupFilePath => Path.Combine(DataDirectory, "totp-setup.txt");
    public string SetupSvgPath => Path.Combine(DataDirectory, "totp-setup.svg");

    public ServerConfig Current => Volatile.Read(ref _current);

    public ServerConfigStore(string configPath) {
        ConfigPath = Path.GetFullPath(configPath);
        DataDirectory = Path.GetDirectoryName(ConfigPath) ?? AppContext.BaseDirectory;
        Directory.CreateDirectory(DataDirectory);
        _current = LoadOrCreate();
    }

    private ServerConfig LoadOrCreate() {
        if (!File.Exists(ConfigPath)) {
            var created = new ServerConfig();
            Save(created);
            return created;
        }

        byte[] bytes = File.ReadAllBytes(ConfigPath);
        var loaded = JsonSerializer.Deserialize(bytes, ServerConfigJsonContext.Default.ServerConfig)
            ?? new ServerConfig();
        Normalize(loaded);
        return loaded;
    }

    public void Update(Action<ServerConfig> mutator) {
        lock (_writeLock) {
            byte[] snapshotBytes = JsonSerializer.SerializeToUtf8Bytes(_current, ServerConfigJsonContext.Default.ServerConfig);
            var clone = JsonSerializer.Deserialize(snapshotBytes, ServerConfigJsonContext.Default.ServerConfig)
                ?? new ServerConfig();
            mutator(clone);
            Normalize(clone);
            SaveInternal(clone);
            Volatile.Write(ref _current, clone);
        }
    }

    public void Save(ServerConfig config) {
        lock (_writeLock) {
            Normalize(config);
            SaveInternal(config);
            Volatile.Write(ref _current, config);
        }
    }

    private void SaveInternal(ServerConfig config) {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(config, ServerConfigJsonContext.Default.ServerConfig);
        string tmpPath = ConfigPath + ".tmp";
        WriteProtectedFile(tmpPath, json);
        File.Move(tmpPath, ConfigPath, overwrite: true);
        TrySetOwnerReadWrite(ConfigPath);
    }

    public static void WriteProtectedFile(string path, byte[] content) {
        var options = new FileStreamOptions {
            Mode = FileMode.Create,
            Access = FileAccess.Write,
            Share = FileShare.None
        };
        if (!OperatingSystem.IsWindows()) {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var fs = new FileStream(path, options)) {
            fs.Write(content);
            fs.Flush(flushToDisk: true);
        }

        TrySetOwnerReadWrite(path);
    }

    private static void TrySetOwnerReadWrite(string path) {
        if (OperatingSystem.IsWindows()) {
            return;
        }

        try {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        } catch {
            // Best-effort on filesystems without POSIX permissions.
        }
    }

    private static void Normalize(ServerConfig config) {
        if (config.AdminTotp.Digits is not (6 or 8)) {
            config.AdminTotp.Digits = 6;
        }

        if (config.AdminTotp.PeriodSeconds < 15) {
            config.AdminTotp.PeriodSeconds = 30;
        }

        if (config.AdminTotp.SessionHours < 1) {
            config.AdminTotp.SessionHours = 12;
        }

        if (config.IpBan.WindowSeconds < 10) {
            config.IpBan.WindowSeconds = 60;
        }

        if (config.IpBan.MaxFailures < 1) {
            config.IpBan.MaxFailures = 5;
        }

        if (config.IpBan.VersionErrorMaxFailures < config.IpBan.MaxFailures) {
            config.IpBan.VersionErrorMaxFailures = Math.Max(15, config.IpBan.MaxFailures);
        }

        if (config.IpBan.BanTiersMinutes.Length == 0) {
            config.IpBan.BanTiersMinutes = [15, 60, 360, 1440];
        }

        if (config.GlobalBandwidthKbps < 256) {
            config.GlobalBandwidthKbps = 256;
        }

        config.FileMinSharePercent = Math.Clamp(config.FileMinSharePercent, 5, 50);
    }
}
