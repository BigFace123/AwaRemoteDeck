using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.FileProviders;
using RemoteDeck.RelayServer;
using RemoteDeck.RelayServer.State;

const string AdminCookieName = "rd_admin_session";

string configPath = Environment.GetEnvironmentVariable("REMOTEDECK_CONFIG")
    ?? Path.Combine(AppContext.BaseDirectory, "server.json");

var configStore = new ServerConfigStore(configPath);
var audit = new AuditRingBuffer(500, () => configStore.Current, configStore.DataDirectory);
var totpAuth = new AdminTotpAuth(configStore, TimeProvider.System, audit);

if (args.Contains("--reset-admin-totp", StringComparer.OrdinalIgnoreCase)) {
    string? resetGuide = totpAuth.EnsureInitialized(forceReset: true);
    Console.WriteLine("管理员 TOTP 密钥已重置，已生成新的绑定引导文件：");
    Console.WriteLine(configStore.SetupFilePath);
    Console.WriteLine();
    Console.WriteLine(resetGuide);
    return 0;
}

string? initialGuide = totpAuth.EnsureInitialized(forceReset: false);
if (initialGuide is not null) {
    Console.WriteLine("检测到首次启动，已自动生成管理员 TOTP 密钥与一次性绑定引导文件：");
    Console.WriteLine(configStore.SetupFilePath);
    Console.WriteLine();
    Console.WriteLine(initialGuide);
}

var ipBan = new IpBanGuard(() => configStore.Current, TimeProvider.System, audit);
var pairCodes = new PairCodeRegistry(() => configStore.Current, TimeProvider.System, audit);
var sessions = new SessionRegistry(() => configStore.Current, pairCodes, TimeProvider.System, audit);
var wsHandler = new RelayWebSocketHandler(configStore, ipBan, pairCodes, sessions, audit);

var builder = WebApplication.CreateSlimBuilder(args);
var startupConfig = configStore.Current;

string listenUrl = Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? startupConfig.ListenUrl;
builder.WebHost.UseUrls(listenUrl);

builder.Services.ConfigureHttpJsonOptions(options => {
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AdminApiJsonContext.Default);
});

builder.Services.Configure<ForwardedHeadersOptions>(options => {
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();

    foreach (string entry in startupConfig.KnownProxies) {
        string trimmed = entry.Trim();
        if (System.Net.IPNetwork.TryParse(trimmed, out var network)) {
            options.KnownIPNetworks.Add(network);
        } else if (IPAddress.TryParse(trimmed, out var ip)) {
            options.KnownProxies.Add(ip);
        }
    }
});

var app = builder.Build();
app.UseForwardedHeaders();

app.UseWebSockets(new WebSocketOptions {
    KeepAliveInterval = TimeSpan.FromSeconds(Math.Clamp(startupConfig.WebSocketKeepAliveSeconds, 10, 60))
});

// Pre-check IpBanGuard for all requests except /healthz.
app.Use(async (context, next) => {
    if (context.Request.Path.Equals("/healthz", StringComparison.OrdinalIgnoreCase)) {
        await next(context);
        return;
    }

    if (ipBan.IsBanned(context.Connection.RemoteIpAddress, out var ban) && ban is not null) {
        if (ipBan.ShouldLogBannedHit(ban.Key)) {
            audit.Add("ban", $"拦截已封禁来源 {ban.Key} 访问 {context.Request.Path}", ban.Key);
        }

        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync("请求失败次数过多，当前网络已被临时限制，请稍后再试");
        return;
    }

    await next(context);
});

// Static embedded single-page admin console.
var embeddedProvider = new ManifestEmbeddedFileProvider(Assembly.GetExecutingAssembly(), "wwwroot");
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = embeddedProvider });
app.UseStaticFiles(new StaticFileOptions { FileProvider = embeddedProvider });

// Helper for zero-reflection AOT-safe JSON responses.
static async Task WriteJsonAsync<T>(HttpContext ctx, T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, int statusCode = StatusCodes.Status200OK) {
    ctx.Response.StatusCode = statusCode;
    ctx.Response.ContentType = "application/json; charset=utf-8";
    await JsonSerializer.SerializeAsync(ctx.Response.Body, value, typeInfo, ctx.RequestAborted);
}

// Minimal container health check (no version or internal state leaked).
app.MapGet("/healthz", (RequestDelegate)(async ctx => {
    ctx.Response.StatusCode = StatusCodes.Status200OK;
    ctx.Response.ContentType = "text/plain";
    await ctx.Response.WriteAsync("OK", ctx.RequestAborted);
}));

// Relay WebSocket endpoint.
app.Map("/ws/relay", (RequestDelegate)(async context => {
    await wsHandler.HandleAsync(context);
}));

// Admin authentication & API.
bool IsAdminAuthenticated(HttpContext ctx) =>
    ctx.Request.Cookies.TryGetValue(AdminCookieName, out string? token) && totpAuth.ValidateSession(token);

long lastBytes = 0;
long lastTicks = Environment.TickCount64;
long cachedRateBps = 0;

AdminOverviewSnapshot BuildSnapshot(string? logCategory = null) {
    long nowTicks = Environment.TickCount64;
    long curBytes = sessions.TotalBytesRelayed;
    long dtMs = nowTicks - lastTicks;
    if (dtMs >= 500) {
        long delta = Math.Max(0, curBytes - lastBytes);
        cachedRateBps = delta * 1000 / dtMs;
        lastBytes = curBytes;
        lastTicks = nowTicks;
    }

    var cfg = configStore.Current;
    var activeSessions = sessions.GetSnapshots();
    var activeCodes = pairCodes.GetActiveSnapshots();
    var activeBans = ipBan.GetActiveBans();
    var logs = audit.GetRecent(logCategory, 150);

    return new AdminOverviewSnapshot(
        cfg.AllowNewPairCodes,
        cfg.GlobalBandwidthKbps,
        cfg.FileMinSharePercent,
        curBytes,
        cachedRateBps,
        activeSessions.Count,
        activeCodes.Count,
        activeBans.Count,
        cfg.IpBan.WindowSeconds,
        cfg.IpBan.MaxFailures,
        cfg.IpBan.BanTiersMinutes.Length > 0 ? cfg.IpBan.BanTiersMinutes[0] : 15,
        activeSessions,
        activeCodes,
        activeBans,
        logs,
        DateTimeOffset.UtcNow.ToUnixTimeSeconds());
}

app.MapGet("/api/admin/me", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    await WriteJsonAsync(ctx, new AdminLoginResponse(true), AdminApiJsonContext.Default.AdminLoginResponse);
}));

app.MapPost("/api/admin/login", (RequestDelegate)(async ctx => {
    var remoteIp = ctx.Connection.RemoteIpAddress;
    string key = IpBanGuard.NormalizeKey(remoteIp);

    AdminLoginRequest? req;
    try {
        req = await JsonSerializer.DeserializeAsync(ctx.Request.Body, AdminApiJsonContext.Default.AdminLoginRequest, ctx.RequestAborted);
    } catch (JsonException) {
        ipBan.RecordFailure(remoteIp, "管理台登录 JSON 无效");
        await WriteJsonAsync(ctx, new AdminLoginResponse(false, "请求格式无效"), AdminApiJsonContext.Default.AdminLoginResponse, StatusCodes.Status400BadRequest);
        return;
    }

    var status = totpAuth.VerifyCode(req?.Code, key);
    if (status == TotpVerifyStatus.CooldownActive) {
        ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        return;
    }

    if (status != TotpVerifyStatus.Success) {
        ipBan.RecordFailure(remoteIp, status == TotpVerifyStatus.ReplayRejected ? "TOTP 重放" : "TOTP 验证失败");
        await WriteJsonAsync(
            ctx,
            new AdminLoginResponse(false, "动态口令无效或已过期"),
            AdminApiJsonContext.Default.AdminLoginResponse,
            StatusCodes.Status401Unauthorized);
        return;
    }

    string token = totpAuth.CreateSession();
    var cookieOptions = new CookieOptions {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = ctx.Request.IsHttps,
        Path = "/",
        MaxAge = TimeSpan.FromHours(configStore.Current.AdminTotp.SessionHours)
    };
    ctx.Response.Cookies.Append(AdminCookieName, token, cookieOptions);
    await WriteJsonAsync(ctx, new AdminLoginResponse(true), AdminApiJsonContext.Default.AdminLoginResponse);
}));

app.MapPost("/api/admin/logout", (RequestDelegate)(ctx => {
    if (ctx.Request.Cookies.TryGetValue(AdminCookieName, out string? token)) {
        totpAuth.RevokeSession(token);
    }

    ctx.Response.Cookies.Delete(AdminCookieName, new CookieOptions { Path = "/" });
    ctx.Response.StatusCode = StatusCodes.Status200OK;
    return Task.CompletedTask;
}));

app.MapGet("/api/admin/overview", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    string? category = ctx.Request.Query["category"].FirstOrDefault();
    await WriteJsonAsync(ctx, BuildSnapshot(category), AdminApiJsonContext.Default.AdminOverviewSnapshot);
}));

app.MapGet("/api/admin/events", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers["X-Accel-Buffering"] = "no";

    while (!ctx.RequestAborted.IsCancellationRequested) {
        string payload = JsonSerializer.Serialize(BuildSnapshot(), AdminApiJsonContext.Default.AdminOverviewSnapshot);
        await ctx.Response.WriteAsync($"data: {payload}\n\n", ctx.RequestAborted);
        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
        try {
            await Task.Delay(TimeSpan.FromSeconds(1), ctx.RequestAborted);
        } catch (OperationCanceledException) {
            break;
        }
    }
}));

app.MapPost("/api/admin/pair-toggle", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    var req = await JsonSerializer.DeserializeAsync(ctx.Request.Body, AdminApiJsonContext.Default.TogglePairRequest, ctx.RequestAborted);
    if (req is null) {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    configStore.Update(c => c.AllowNewPairCodes = req.AllowNewPairCodes);
    audit.Add("config", req.AllowNewPairCodes ? "已开启「允许生成新配对码」" : "已暂停「允许生成新配对码」");
    await WriteJsonAsync(ctx, BuildSnapshot(), AdminApiJsonContext.Default.AdminOverviewSnapshot);
}));

app.MapPost("/api/admin/bandwidth", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    var req = await JsonSerializer.DeserializeAsync(ctx.Request.Body, AdminApiJsonContext.Default.UpdateBandwidthRequest, ctx.RequestAborted);
    if (req is null) {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    configStore.Update(c => {
        c.GlobalBandwidthKbps = Math.Max(256, req.GlobalBandwidthKbps);
        c.FileMinSharePercent = Math.Clamp(req.FileMinSharePercent, 5, 50);
    });
    audit.Add("config", $"已更新限速策略：{configStore.Current.GlobalBandwidthKbps} Kbps，文件保底 {configStore.Current.FileMinSharePercent}%");
    await WriteJsonAsync(ctx, BuildSnapshot(), AdminApiJsonContext.Default.AdminOverviewSnapshot);
}));

app.MapPost("/api/admin/ban-policy", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    var req = await JsonSerializer.DeserializeAsync(ctx.Request.Body, AdminApiJsonContext.Default.UpdateBanPolicyRequest, ctx.RequestAborted);
    if (req is null) {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    configStore.Update(c => {
        c.IpBan.WindowSeconds = Math.Clamp(req.WindowSeconds, 10, 600);
        c.IpBan.MaxFailures = Math.Clamp(req.MaxFailures, 1, 100);
        var tiers = c.IpBan.BanTiersMinutes.Length > 0 ? (int[])c.IpBan.BanTiersMinutes.Clone() : [15, 60, 360, 1440];
        tiers[0] = Math.Clamp(req.DefaultBanMinutes, 1, 1440);
        c.IpBan.BanTiersMinutes = tiers;
    });
    audit.Add("config", $"已更新防爆破策略：窗口 {configStore.Current.IpBan.WindowSeconds}s，阈值 {configStore.Current.IpBan.MaxFailures}，首档封禁 {configStore.Current.IpBan.BanTiersMinutes[0]}m");
    await WriteJsonAsync(ctx, BuildSnapshot(), AdminApiJsonContext.Default.AdminOverviewSnapshot);
}));

app.MapPost("/api/admin/sessions/{id}/disconnect", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    string id = ctx.Request.RouteValues["id"]?.ToString() ?? string.Empty;
    await sessions.CloseSessionAsync(id, "管理员强制断开", byAdmin: true);
    await WriteJsonAsync(ctx, BuildSnapshot(), AdminApiJsonContext.Default.AdminOverviewSnapshot);
}));

app.MapPost("/api/admin/pair-codes/{code}/revoke", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    string code = ctx.Request.RouteValues["code"]?.ToString() ?? string.Empty;
    pairCodes.Revoke(code);
    await WriteJsonAsync(ctx, BuildSnapshot(), AdminApiJsonContext.Default.AdminOverviewSnapshot);
}));

app.MapPost("/api/admin/bans/unban", (RequestDelegate)(async ctx => {
    if (!IsAdminAuthenticated(ctx)) {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        return;
    }

    string key = ctx.Request.Query["key"].FirstOrDefault() ?? string.Empty;
    ipBan.Unban(key);
    await WriteJsonAsync(ctx, BuildSnapshot(), AdminApiJsonContext.Default.AdminOverviewSnapshot);
}));

// Graceful shutdown & periodic cleanup.
var cleanupTimer = new Timer(_ => {
    ipBan.CleanupExpired();
    pairCodes.CleanupExpired();
}, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() => {
    cleanupTimer.Dispose();
    sessions.CloseAllAsync("服务端正在关闭").GetAwaiter().GetResult();
});

audit.Add("system", $"RemoteDeck.RelayServer 已启动，监听 {listenUrl}");
await app.RunAsync();
return 0;
