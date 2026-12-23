using System.Net;
using System.Text;
using RemoteDeck.RelayServer.State;
using Xunit;

namespace RemoteDeck.RelayServer.Tests;

internal sealed class FakeTimeProvider(DateTimeOffset initial) : TimeProvider {
    private DateTimeOffset _now = initial;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan delta) => _now = _now.Add(delta);
}

public sealed class RelayServerSecurityTests {
    [Fact]
    public void Totp_MatchesRfc6238Sha1Vector() {
        // RFC 6238 test secret: "12345678901234567890"
        byte[] secret = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("94287082", AdminTotpAuth.ComputeTotp(secret, 59 / 30, digits: 8));
        Assert.Equal("07081804", AdminTotpAuth.ComputeTotp(secret, 1111111109 / 30, digits: 8));
        Assert.Equal("287082", AdminTotpAuth.ComputeTotp(secret, 59 / 30, digits: 6));
    }

    [Fact]
    public void AdminTotpAuth_PreventsReplayAndDeletesSetupFileOnFirstLogin() {
        string dir = Path.Combine(Path.GetTempPath(), "rd-totp-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            var store = new ServerConfigStore(Path.Combine(dir, "server.json"));
            var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
            var auth = new AdminTotpAuth(store, clock);

            string? guide = auth.EnsureInitialized();
            Assert.NotNull(guide);
            Assert.True(File.Exists(store.SetupFilePath));

            byte[] secret = AdminTotpAuth.FromBase32(store.Current.AdminTotp.SecretBase32);
            long step = clock.GetUtcNow().ToUnixTimeSeconds() / 30;
            string code = AdminTotpAuth.ComputeTotp(secret, step, 6);

            Assert.Equal(TotpVerifyStatus.Success, auth.VerifyCode(code));
            Assert.False(File.Exists(store.SetupFilePath));
            Assert.True(store.Current.AdminTotp.SetupCompleted);

            // Replaying same step must be rejected.
            Assert.Equal(TotpVerifyStatus.ReplayRejected, auth.VerifyCode(code));
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void IpBanGuard_AggregatesIpv6By64AndExemptsKnownProxies() {
        var cfg = new ServerConfig {
            KnownProxies = ["10.0.0.1"],
            IpAllowList = ["192.168.1.0/24"],
            IpBan = new IpBanConfig {
                WindowSeconds = 60,
                MaxFailures = 3,
                BanTiersMinutes = [15, 60]
            }
        };
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var guard = new IpBanGuard(() => cfg, clock);

        // Exempt proxy never gets banned.
        var proxyIp = IPAddress.Parse("10.0.0.1");
        for (int i = 0; i < 10; i++) {
            guard.RecordFailure(proxyIp, "test");
        }
        Assert.False(guard.IsBanned(proxyIp, out _));

        // IPv6 addresses in same /64 share bucket.
        var v6a = IPAddress.Parse("2001:db8:abcd:1234::1");
        var v6b = IPAddress.Parse("2001:db8:abcd:1234::beef");
        Assert.Equal(IpBanGuard.NormalizeKey(v6a), IpBanGuard.NormalizeKey(v6b));

        guard.RecordFailure(v6a, "err1");
        guard.RecordFailure(v6b, "err2");
        Assert.False(guard.IsBanned(v6a, out _));
        guard.RecordFailure(v6a, "err3");
        Assert.True(guard.IsBanned(v6b, out var ban));
        Assert.NotNull(ban);
        Assert.True(guard.Unban(ban.Key));
        Assert.False(guard.IsBanned(v6b, out _));
    }

    [Fact]
    public void PairCodeRegistry_RespectsAllowNewPairCodesToggle() {
        var cfg = new ServerConfig { AllowNewPairCodes = false };
        var reg = new PairCodeRegistry(() => cfg);
        Assert.Null(reg.Issue("1.2.3.4", "Host", null!));
    }
}
