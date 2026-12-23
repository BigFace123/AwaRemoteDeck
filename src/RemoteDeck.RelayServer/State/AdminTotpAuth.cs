using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace RemoteDeck.RelayServer.State;

public enum TotpVerifyStatus {
    Success,
    InvalidCode,
    ReplayRejected,
    CooldownActive
}

public sealed class AdminTotpAuth {
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private readonly ServerConfigStore _configStore;
    private readonly TimeProvider _timeProvider;
    private readonly AuditRingBuffer? _audit;
    private readonly object _verifyLock = new();
    private readonly List<DateTimeOffset> _globalFailures = [];
    private DateTimeOffset? _cooldownUntil;
    private long _lastUsedStep = -1;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _sessions = new(StringComparer.Ordinal);

    public AdminTotpAuth(ServerConfigStore configStore, TimeProvider? timeProvider = null, AuditRingBuffer? audit = null) {
        _configStore = configStore;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _audit = audit;
    }

    public string? EnsureInitialized(bool forceReset = false) {
        var cfg = _configStore.Current;
        if (!forceReset && !string.IsNullOrWhiteSpace(cfg.AdminTotp.SecretBase32)) {
            return null;
        }

        byte[] secretBytes = RandomNumberGenerator.GetBytes(20); // 160-bit key
        string base32 = ToBase32(secretBytes);

        _configStore.Update(c => {
            c.AdminTotp.SecretBase32 = base32;
            c.AdminTotp.SetupCompleted = false;
        });

        lock (_verifyLock) {
            _lastUsedStep = -1;
            _globalFailures.Clear();
            _cooldownUntil = null;
        }

        _sessions.Clear();

        string setupText = WriteSetupArtifacts(base32);
        return setupText;
    }

    private string WriteSetupArtifacts(string base32) {
        var totp = _configStore.Current.AdminTotp;
        string uri = BuildOtpAuthUri(totp.Issuer, totp.Account, base32, totp.Digits, totp.PeriodSeconds);

        var sb = new StringBuilder();
        sb.AppendLine("=== RemoteDeck 管理员动态口令 (TOTP) 首次绑定引导 ===");
        sb.AppendLine("首次成功登录管理台后，本文件将被自动删除。请妥善保管，切勿外泄。");
        sb.AppendLine();
        sb.AppendLine($"Base32 密钥: {base32}");
        sb.AppendLine($"otpauth URI: {uri}");
        sb.AppendLine();

        try {
            var matrix = QrCodeRenderer.Encode(uri);
            sb.AppendLine("扫码绑定（支持 Google Authenticator / Authy / 1Password / Bitwarden 等）：");
            sb.AppendLine();
            sb.Append(QrCodeRenderer.RenderAscii(matrix, quietZone: 4));

            string svg = QrCodeRenderer.RenderSvg(matrix, quietZone: 4, scale: 6);
            ServerConfigStore.WriteProtectedFile(_configStore.SetupSvgPath, Encoding.UTF8.GetBytes(svg));
        } catch {
            sb.AppendLine("（未能生成二维码矩阵，请手动输入上方 Base32 密钥或 otpauth URI）");
        }

        string text = sb.ToString();
        ServerConfigStore.WriteProtectedFile(_configStore.SetupFilePath, Encoding.UTF8.GetBytes(text));
        return text;
    }

    public TotpVerifyStatus VerifyCode(string? rawCode, string? sourceKey = null) {
        string normalized = NormalizeDigits(rawCode);
        var cfg = _configStore.Current;
        var totp = cfg.AdminTotp;
        var limit = cfg.AdminLoginLimit;
        var now = _timeProvider.GetUtcNow();

        lock (_verifyLock) {
            if (_cooldownUntil is DateTimeOffset until && now < until) {
                return TotpVerifyStatus.CooldownActive;
            }

            PruneFailures(now - TimeSpan.FromMinutes(1));

            if (normalized.Length != totp.Digits || string.IsNullOrWhiteSpace(totp.SecretBase32)) {
                RecordGlobalFailure(now, limit);
                return TotpVerifyStatus.InvalidCode;
            }

            byte[] secret = FromBase32(totp.SecretBase32);
            long currentStep = now.ToUnixTimeSeconds() / totp.PeriodSeconds;
            byte[] providedBytes = Encoding.ASCII.GetBytes(normalized);

            bool matched = false;
            long matchedStep = -1;

            for (int delta = -totp.AllowedDriftSteps; delta <= totp.AllowedDriftSteps; delta++) {
                long step = currentStep + delta;
                if (step < 0) {
                    continue;
                }

                string expected = ComputeTotp(secret, step, totp.Digits);
                byte[] expectedBytes = Encoding.ASCII.GetBytes(expected);
                if (CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes)) {
                    matched = true;
                    matchedStep = step;
                    break;
                }
            }

            if (!matched) {
                RecordGlobalFailure(now, limit);
                return TotpVerifyStatus.InvalidCode;
            }

            if (matchedStep <= _lastUsedStep) {
                RecordGlobalFailure(now, limit);
                return TotpVerifyStatus.ReplayRejected;
            }

            _lastUsedStep = matchedStep;
            _globalFailures.Clear();
            _cooldownUntil = null;
        }

        if (!totp.SetupCompleted) {
            _configStore.Update(c => c.AdminTotp.SetupCompleted = true);
            TryDeleteFile(_configStore.SetupFilePath);
            TryDeleteFile(_configStore.SetupSvgPath);
            _audit?.Add("auth", "管理员已完成首次动态口令登录，绑定引导文件已自动销毁", sourceKey);
        } else {
            _audit?.Add("auth", "管理员动态口令登录成功", sourceKey);
        }

        return TotpVerifyStatus.Success;
    }

    public string CreateSession() {
        byte[] raw = RandomNumberGenerator.GetBytes(32);
        string token = Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        int hours = _configStore.Current.AdminTotp.SessionHours;
        _sessions[token] = _timeProvider.GetUtcNow().AddHours(hours);
        return token;
    }

    public bool ValidateSession(string? token) {
        if (string.IsNullOrEmpty(token)) {
            return false;
        }

        var now = _timeProvider.GetUtcNow();
        foreach (var kv in _sessions) {
            if (kv.Value <= now) {
                _sessions.TryRemove(kv.Key, out _);
                continue;
            }

            byte[] a = Encoding.ASCII.GetBytes(kv.Key);
            byte[] b = Encoding.ASCII.GetBytes(token);
            if (a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b)) {
                return true;
            }
        }

        return false;
    }

    public void RevokeSession(string? token) {
        if (!string.IsNullOrEmpty(token)) {
            _sessions.TryRemove(token, out _);
        }
    }

    public bool IsInCooldown() {
        lock (_verifyLock) {
            return _cooldownUntil is DateTimeOffset until && _timeProvider.GetUtcNow() < until;
        }
    }

    private void RecordGlobalFailure(DateTimeOffset now, AdminLoginLimitConfig limit) {
        _globalFailures.Add(now);
        if (_globalFailures.Count > limit.MaxFailuresPerMinute) {
            _cooldownUntil = now.AddSeconds(Math.Max(10, limit.CooldownSeconds));
            _audit?.Add("auth", $"管理台全局登录失败过多，触发 {limit.CooldownSeconds} 秒冷却");
        }
    }

    private void PruneFailures(DateTimeOffset cutoff) {
        int removeCount = 0;
        while (removeCount < _globalFailures.Count && _globalFailures[removeCount] < cutoff) {
            removeCount++;
        }

        if (removeCount > 0) {
            _globalFailures.RemoveRange(0, removeCount);
        }
    }

    private static void TryDeleteFile(string path) {
        try {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        } catch {
            // Best-effort cleanup.
        }
    }

    private static string NormalizeDigits(string? raw) {
        if (string.IsNullOrWhiteSpace(raw)) {
            return string.Empty;
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw) {
            if (c is >= '0' and <= '9') {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    public static string BuildOtpAuthUri(string issuer, string account, string secretBase32, int digits = 6, int period = 30) {
        string label = Uri.EscapeDataString($"{issuer}:{account}");
        string encIssuer = Uri.EscapeDataString(issuer);
        return $"otpauth://totp/{label}?secret={secretBase32}&issuer={encIssuer}&algorithm=SHA1&digits={digits}&period={period}";
    }

    public static string ComputeTotp(byte[] secret, long timeStep, int digits = 6) {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, timeStep);

        Span<byte> hash = stackalloc byte[20];
        HMACSHA1.HashData(secret, counter, hash);

        int offset = hash[^1] & 0x0F;
        int binary = ((hash[offset] & 0x7F) << 24)
            | ((hash[offset + 1] & 0xFF) << 16)
            | ((hash[offset + 2] & 0xFF) << 8)
            | (hash[offset + 3] & 0xFF);

        int mod = digits == 8 ? 100_000_000 : 1_000_000;
        int otp = binary % mod;
        return digits == 8 ? otp.ToString("D8") : otp.ToString("D6");
    }

    public static string ToBase32(ReadOnlySpan<byte> bytes) {
        if (bytes.Length == 0) {
            return string.Empty;
        }

        var sb = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = bytes[0];
        int next = 1;
        int bitsLeft = 8;

        while (bitsLeft > 0 || next < bytes.Length) {
            if (bitsLeft < 5) {
                if (next < bytes.Length) {
                    buffer <<= 8;
                    buffer |= bytes[next++];
                    bitsLeft += 8;
                } else {
                    int pad = 5 - bitsLeft;
                    buffer <<= pad;
                    bitsLeft += pad;
                }
            }

            int index = (buffer >> (bitsLeft - 5)) & 0x1F;
            bitsLeft -= 5;
            sb.Append(Base32Alphabet[index]);
        }

        return sb.ToString();
    }

    public static byte[] FromBase32(string base32) {
        var cleaned = new List<char>(base32.Length);
        foreach (char c in base32) {
            if (c is ' ' or '-' or '=') {
                continue;
            }

            cleaned.Add(char.ToUpperInvariant(c));
        }

        if (cleaned.Count == 0) {
            return [];
        }

        var output = new List<byte>(cleaned.Count * 5 / 8);
        int buffer = 0;
        int bitsLeft = 0;

        foreach (char c in cleaned) {
            int val = Base32Alphabet.IndexOf(c);
            if (val < 0) {
                throw new FormatException($"Invalid Base32 character: {c}");
            }

            buffer = (buffer << 5) | val;
            bitsLeft += 5;
            if (bitsLeft >= 8) {
                output.Add((byte)((buffer >> (bitsLeft - 8)) & 0xFF));
                bitsLeft -= 8;
            }
        }

        return output.ToArray();
    }
}
