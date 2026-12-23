using System.Text.Json.Serialization;
using RemoteDeck.RelayServer.State;

namespace RemoteDeck.RelayServer;

public sealed record AdminLoginRequest(string Code);

public sealed record AdminLoginResponse(bool Ok, string? Message = null);

public sealed record TogglePairRequest(bool AllowNewPairCodes);

public sealed record UpdateBandwidthRequest(int GlobalBandwidthKbps, int FileMinSharePercent);

public sealed record UpdateBanPolicyRequest(int WindowSeconds, int MaxFailures, int DefaultBanMinutes);

public sealed record AdminOverviewSnapshot(
    bool AllowNewPairCodes,
    int GlobalBandwidthKbps,
    int FileMinSharePercent,
    long TotalBytesRelayed,
    long RelayBytesPerSecond,
    int ActiveSessionCount,
    int ActivePairCodeCount,
    int ActiveBanCount,
    int BanWindowSeconds,
    int BanMaxFailures,
    int BanDefaultMinutes,
    IReadOnlyList<SessionSnapshot> Sessions,
    IReadOnlyList<PairCodeSnapshot> PairCodes,
    IReadOnlyList<IpBanEntry> Bans,
    IReadOnlyList<AuditLogEntry> Logs,
    long ServerTimeUnixSeconds);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AdminLoginRequest))]
[JsonSerializable(typeof(AdminLoginResponse))]
[JsonSerializable(typeof(TogglePairRequest))]
[JsonSerializable(typeof(UpdateBandwidthRequest))]
[JsonSerializable(typeof(UpdateBanPolicyRequest))]
[JsonSerializable(typeof(AdminOverviewSnapshot))]
[JsonSerializable(typeof(SessionSnapshot))]
[JsonSerializable(typeof(PairCodeSnapshot))]
[JsonSerializable(typeof(IpBanEntry))]
[JsonSerializable(typeof(AuditLogEntry))]
public partial class AdminApiJsonContext : JsonSerializerContext;
