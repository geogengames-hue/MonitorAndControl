using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using MonitorAndControl.Data;
using MonitorAndControl.Models;
using MonitorAndControl.Services;
using MonitorAndControl.ScreenTime;

namespace MonitorAndControl.Web;

public class DashboardServer
{
    private static WebApplication? _app;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    public static int Port { get; set; } = 5000;
    private static string _adminToken = "";
    private static bool _adminPasswordSet;
    private static readonly ConcurrentDictionary<string, AuthAttemptState> AuthAttempts = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxFailedLoginAttempts = 5;
    private static readonly TimeSpan AuthLockoutDuration = TimeSpan.FromMinutes(5);
    private const string AdminCookieName = "DeviceMonAdminToken";
    public static Action<string>? LoginLockoutDetected { get; set; }

    private static string ResolveDashboardBindAddress(AppConfig config)
    {
        if (!config.EnableRemoteDashboard)
            return "127.0.0.1";

        var configured = config.DashboardBindAddress?.Trim();
        if (string.IsNullOrWhiteSpace(configured) ||
            configured.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            configured.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            configured.Equals("::1", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(configured))
                Logger.Instance.Warn($"EnableRemoteDashboard is true but DashboardBindAddress is '{configured}'; binding to 0.0.0.0 for LAN access.");
            return "0.0.0.0";
        }

        return configured;
    }

    public static async Task StartAsync(UsageDatabase db, WindowTracker tracker, LimitEnforcer enforcer,
        SchedulerService scheduler, UsageTracker usageTracker, EmailService emailService, AppConfig config)
    {
        var port = config.DashboardPort;
        Port = port;
        _adminToken = await GetOrCreateAdminTokenAsync(db);
        _adminPasswordSet = !string.IsNullOrEmpty(await db.GetSettingAsync("DashboardAdminPasswordHash", ""));

        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        Directory.CreateDirectory(wwwroot);

        // ASP.NET's default host eagerly loads appsettings.json from the content
        // root while CreateBuilder runs and throws if it is malformed - which would
        // take the dashboard down whenever appsettings.json is corrupt or tampered
        // with. DeviceMon passes its own AppConfig, so the host does not need that
        // file: point the content root at a dedicated empty directory (so the
        // optional appsettings load finds nothing) while still serving the real
        // wwwroot via WebRootPath and the explicit file provider below.
        var hostRoot = Path.Combine(AppPaths.DataDir, "webhost");
        Directory.CreateDirectory(hostRoot);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = hostRoot,
            WebRootPath = wwwroot,
            EnvironmentName = "Production"
        });

        var bindAddress = ResolveDashboardBindAddress(config);
        builder.WebHost.UseSetting("urls", $"http://{bindAddress}:{port}");
        Logger.Instance.Info($"Dashboard listening on http://{bindAddress}:{port} (remote enabled: {config.EnableRemoteDashboard})");
        builder.Logging.ClearProviders();
        builder.Logging.AddFilter((provider, category, logLevel) => false);

        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(tracker);
        builder.Services.AddSingleton(enforcer);
        builder.Services.AddSingleton(scheduler);

        _app = builder.Build();

        _app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api") &&
                !ctx.Request.Path.StartsWithSegments("/api/auth") &&
                !ctx.Request.Path.StartsWithSegments("/api/quick"))
            {
                var auth = RequireWriteAccess(ctx);
                if (auth != null)
                {
                    await auth.ExecuteAsync(ctx);
                    return;
                }
            }

            await next();
        });

        _app.Use(async (ctx, next) =>
        {
            if (ShouldGateDashboardAsset(ctx))
            {
                ctx.Response.Redirect("/login.html");
                return;
            }

            await next();
        });

        var fileOpts = new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(wwwroot)
        };
        _app.UseStaticFiles(fileOpts);

        var discovery = new DiscoveryService();
        var notifier = new NotificationService(db);
        MapApiEndpoints(_app, db, tracker, enforcer, scheduler, usageTracker, discovery, notifier, emailService);

        await _app.StartAsync();
    }

    private static void MapApiEndpoints(WebApplication app, UsageDatabase db, WindowTracker tracker,
        LimitEnforcer enforcer, SchedulerService scheduler, UsageTracker usageTracker, DiscoveryService discovery,
        NotificationService notifier, EmailService emailService)
    {
        app.MapGet("/", (HttpContext ctx) =>
        {
            ctx.Response.Redirect("/index.html");
            return Task.CompletedTask;
        });

        app.MapPost("/api/auth/login", async (HttpContext ctx) =>
        {
            var rateLimit = CheckLoginRateLimit(ctx);
            if (rateLimit != null)
                return rateLimit;

            string password = "";
            if (ctx.Request.ContentLength > 0)
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                if (doc.RootElement.TryGetProperty("password", out var pw))
                    password = pw.GetString() ?? "";
            }

            var storedHash = await db.GetSettingAsync("DashboardAdminPasswordHash", "");
            if (string.IsNullOrEmpty(storedHash))
            {
                if (!IsLocalSetupAllowed(ctx))
                    return Results.Json(new { error = "Admin password has not been set locally yet." }, statusCode: StatusCodes.Status403Forbidden);
                return Results.Ok(new { passwordSet = false });
            }

            if (password.Length > 128)
                return Results.BadRequest(new { error = "Admin password is too long." });

            if (!PasswordHasher.Verify(password, storedHash))
            {
                RegisterFailedLogin(ctx);
                return Results.Json(new { error = "Invalid admin password." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            ResetLoginRateLimit(ctx);
            await RotateAdminTokenAsync(db);
            SetAdminCookie(ctx);
            return Results.Ok(new { passwordSet = true });
        });

        app.MapGet("/api/auth/status", () =>
            Results.Ok(new { passwordSet = _adminPasswordSet }));

        app.MapPost("/api/auth/logout", (HttpContext ctx) =>
        {
            ClearAdminCookie(ctx);
            return Results.Ok(new { status = "logged_out" });
        });

        app.MapGet("/api/health", () =>
            Results.Ok(new
            {
                status = "ok",
                machine = Environment.MachineName,
                timestamp = DateTimeOffset.Now,
                runtime = Program.GetRuntimeHealth(Program.GetConfig(), db, emailService)
            }));

        app.MapPost("/api/auth/password", async (HttpContext ctx) =>
        {
            string currentPassword = "";
            string newPassword = "";
            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var root = doc.RootElement;
            if (root.TryGetProperty("currentPassword", out var cp))
                currentPassword = cp.GetString() ?? "";
            if (root.TryGetProperty("newPassword", out var np))
                newPassword = np.GetString() ?? "";

            if (newPassword.Length is < 8 or > 128)
                return Results.BadRequest(new { error = "Admin password must be 8-128 characters." });

            var storedHash = await db.GetSettingAsync("DashboardAdminPasswordHash", "");
            if (!string.IsNullOrEmpty(storedHash))
            {
                var auth = RequireWriteAccess(ctx);
                if (auth != null)
                    return auth;
                if (!PasswordHasher.Verify(currentPassword, storedHash))
                    return Results.Json(new { error = "Current admin password is incorrect." }, statusCode: StatusCodes.Status401Unauthorized);
            }
            else if (!IsLocalSetupAllowed(ctx))
            {
                return Results.Json(
                    new { error = "Initial admin password must be set from a trusted local dashboard before remote access is enabled." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            await db.SetSettingAsync("DashboardAdminPasswordHash", PasswordHasher.Hash(newPassword));
            _adminPasswordSet = true;
            await RotateAdminTokenAsync(db);
            SetAdminCookie(ctx);
            return Results.Ok(new { status = "password_set" });
        });

        app.MapPost("/api/auth/token/rotate", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            await RotateAdminTokenAsync(db);
            SetAdminCookie(ctx);
            Logger.Instance.Warn("Dashboard admin token rotated");
            return Results.Ok(new { status = "rotated" });
        });

        // ?sid= limits the list to one Windows account's own time (without it: everyone added up).
        app.MapGet("/api/usage/today", async (string? sid) =>
        {
            if (!string.IsNullOrEmpty(sid) && !AccountIdentity.IsValidSid(sid))
                return Results.BadRequest(new { error = "Invalid account." });
            return Results.Json(await usageTracker.GetTodayUsageIncludingPendingAsync(sid), JsonOpts);
        });

        app.MapGet("/api/usage/groups/today", async () =>
            Results.Json(await usageTracker.GetTodayGroupUsageIncludingPendingAsync(), JsonOpts));

        app.MapGet("/api/usage/history", async (int days = 7, string? from = null, string? to = null) =>
        {
            DateTime startDate;
            DateTime endDate;

            if (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to))
            {
                if (!DateTime.TryParse(from, out startDate) || !DateTime.TryParse(to, out endDate))
                    return Results.BadRequest(new { error = "Invalid date range." });
                startDate = startDate.Date;
                endDate = endDate.Date;
            }
            else
            {
                days = Math.Clamp(days, 1, 366);
                endDate = ParentClock.Today;
                startDate = endDate.AddDays(-days + 1);
            }

            if (startDate > endDate)
                return Results.BadRequest(new { error = "Start date must be before end date." });
            if ((endDate - startDate).TotalDays > 366)
                return Results.BadRequest(new { error = "History range is limited to 366 days." });

            return Results.Json(await db.GetUsageRangeAsync(startDate, endDate), JsonOpts);
        });

        // Website limits: blocked outright (0 minutes) or a daily allowance. The SYSTEM service turns them into browser policy.
        app.MapGet("/api/site-limits", async () =>
        {
            var rules = await db.GetSiteLimitsAsync();
            var usage = rules.Count == 0 ? new List<SiteUsageRecord>() : await db.GetSiteUsageRangeAsync(ParentClock.Today, ParentClock.Today);
            return Results.Json(SiteLimitLogic.Evaluate(rules, usage), JsonOpts);
        });

        // "Not now" from a phone alert. The phone is not signed in, so the alert carries a single-use token
        // instead; it can only decline the one request it was made for, which grants nothing.
        app.MapPost("/api/quick/decline", async (HttpContext ctx) =>
        {
            if (ctx.Request.ContentLength is null or > 1024) return Results.BadRequest(new { error = "Invalid request." });
            using var doc = await TryParseBodyAsync(ctx);
            var token = doc != null && doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("token", out var t)
                && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            if (!QuickActions.LooksValid(token)) return Results.BadRequest(new { error = "Invalid request." });
            var hash = QuickActions.Hash(token!);
            if (await db.FindQuickActionAsync(hash, DateTimeOffset.UtcNow) is not { } action)
                return Results.Json(new { error = "This link has expired or was already used." }, statusCode: StatusCodes.Status410Gone);
            if (action.RequestId.StartsWith(QuickActions.SitePrefix, StringComparison.Ordinal))
            {
                var answered = await db.AnswerSiteRequestAsync(action.RequestId[QuickActions.SitePrefix.Length..], allowed: false);
                await db.MarkQuickActionUsedAsync(hash);
                Logger.Instance.Info("A website request was declined from a phone alert.");
                return Results.Json(new { message = answered ? "Declined. The child will be told." : "This request was already answered." });
            }
            try
            {
                // Only the request the alert was about; a newer request from the same child stays open.
                var reply = await ScreenTimeClient.SendAsync(action.RequestId.StartsWith(QuickActions.ProgramPrefix, StringComparison.Ordinal)
                    ? new ScreenTimeRequest { Command = "program-block", ProgramName = action.RequestId[QuickActions.ProgramPrefix.Length..] }
                    : new ScreenTimeRequest { Command = "dismiss-request", UserSid = action.UserSid, RequestId = action.RequestId }, ctx.RequestAborted);
                if (!reply.Ok) return Results.Json(new { error = reply.Error }, statusCode: StatusCodes.Status400BadRequest);
                // Used up only once the answer is recorded, so a failed try can be repeated.
                await db.MarkQuickActionUsedAsync(hash);
                if (action.RequestId.StartsWith(QuickActions.ProgramPrefix, StringComparison.Ordinal))
                {
                    var wasWaiting = reply.Data is { } p && p.TryGetProperty("wasWaiting", out var w) && w.ValueKind == JsonValueKind.True;
                    Logger.Instance.Info("A new program was kept blocked from a phone alert.");
                    return Results.Json(new { message = wasWaiting ? "Kept blocked. The child has been told." : "The program is blocked." });
                }
                var dismissed = reply.Data is { } data && data.TryGetProperty("dismissed", out var d) && d.TryGetInt32(out var n) ? n : 0;
                Logger.Instance.Info("A request for more PC time was declined from a phone alert.");
                return Results.Json(new { message = dismissed > 0 ? "Declined. The child has been told." : "This request was already answered." });
            }
            catch { return Results.Json(new { error = "The screen-time service is unavailable." }, statusCode: StatusCodes.Status503ServiceUnavailable); }
        });

        // Whether the child's own session shows a "time left" tray icon.
        app.MapGet("/api/child-view", async () => Results.Json(new
        {
            showTimeLeft = await db.GetSettingAsync("ShowTimeLeft", "false") == "true"
        }, JsonOpts));

        app.MapPost("/api/child-view", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            if (doc == null || !doc.RootElement.TryGetProperty("showTimeLeft", out var v) || v.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Results.BadRequest(new { error = "Invalid request." });
            await db.SetSettingAsync("ShowTimeLeft", v.GetBoolean() ? "true" : "false");
            return Results.Ok();
        });

        // App limits that apply to one Windows account only, counted from that account's own usage.
        app.MapGet("/api/user-limits", async () =>
        {
            var rules = await db.GetUserLimitRulesAsync();
            var used = new Dictionary<string, Dictionary<string, long>>();
            foreach (var sid in rules.Select(r => r.UserSid).Distinct())
                used[sid] = await db.GetUserAppUsageTodayAsync(sid);
            return Results.Json(rules.Select(r => new
            {
                r.AppName, r.UserSid, r.DailyMaxMinutes, r.Enabled,
                usedSeconds = used[r.UserSid].TryGetValue(r.AppName, out var s) ? s : 0
            }), JsonOpts);
        });

        app.MapPost("/api/user-limits", async (HttpContext ctx, AppLimitRule limit) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            limit.AppName = Clean(limit.AppName);
            if (!IsValidAppName(limit.AppName) || limit.DailyMaxMinutes is < 1 or > 1440)
                return Results.BadRequest(new { error = "Limit must have a valid app name and 1-1440 minutes." });
            if (!AccountIdentity.IsValidSid(limit.UserSid))
                return Results.BadRequest(new { error = "Choose a Windows account." });
            if ((await db.GetUserLimitRulesAsync()).Count >= 300)
                return Results.BadRequest(new { error = "Too many account limits." });
            enforcer.ClearExceeded(limit.AppName);
            await db.SaveUserLimitRuleAsync(limit);
            return Results.Ok();
        });

        app.MapDelete("/api/user-limits/{appName}/{userSid}", async (HttpContext ctx, string appName, string userSid) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            appName = Clean(appName);
            if (!IsValidAppName(appName) || !AccountIdentity.IsValidSid(userSid))
                return Results.BadRequest(new { error = "Invalid request." });
            enforcer.ClearExceeded(appName);
            await db.DeleteUserLimitRuleAsync(appName, userSid);
            return Results.Ok();
        });

        // Website rules for one Windows account, counted from that account's own browsing.
        app.MapGet("/api/user-site-limits", async () =>
        {
            var rules = await db.GetUserSiteLimitsAsync();
            var result = new List<object>();
            foreach (var group in rules.GroupBy(r => r.UserSid))
                foreach (var status in SiteLimitLogic.Evaluate(group, await db.GetUserSiteUsageTodayAsync(group.Key)))
                    result.Add(new { status.Host, status.DailyMaxMinutes, status.Enabled, status.UsedSeconds, status.Blocked, userSid = group.Key });
            return Results.Json(result, JsonOpts);
        });

        app.MapPost("/api/user-site-limits", async (HttpContext ctx, SiteLimit limit) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            if (!MonitorAndControl.ScreenTime.SiteBlocking.TryNormalizeHost(limit.Host, out var host))
                return Results.BadRequest(new { error = "Enter a site name such as youtube.com." });
            if (limit.DailyMaxMinutes is < -1 or > 1440)
                return Results.BadRequest(new { error = "Minutes per day must be 0 (block), 1 to 1440, or -1 (always allowed)." });
            if (!AccountIdentity.IsValidSid(limit.UserSid))
                return Results.BadRequest(new { error = "Choose a Windows account." });
            var existing = await db.GetUserSiteLimitsAsync(limit.UserSid);
            if (existing.Count >= MonitorAndControl.ScreenTime.SiteBlocking.MaxHosts && !existing.Any(r => r.Host == host))
                return Results.BadRequest(new { error = "Too many website rules." });
            limit.Host = host;
            await db.SaveUserSiteLimitAsync(limit);
            var stillBlocked = await SiteRequestService.AnswerOpenedAsync(db, host, limit.UserSid);
            return Results.Json(new { host, stillBlocked });
        });

        app.MapDelete("/api/user-site-limits/{host}/{userSid}", async (HttpContext ctx, string host, string userSid) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            if (!MonitorAndControl.ScreenTime.SiteBlocking.TryNormalizeHost(host, out var clean) || !AccountIdentity.IsValidSid(userSid))
                return Results.BadRequest(new { error = "Invalid request." });
            await db.DeleteUserSiteLimitAsync(clean, userSid);
            return Results.Ok();
        });

        // Browser-wide switches: only listed sites may open, and forced SafeSearch / YouTube Restricted Mode.
        app.MapGet("/api/site-settings", async () => Results.Json(new
        {
            allowOnly = await db.GetSettingAsync("SiteAllowOnly", "false") == "true",
            safeBrowsing = await db.GetSettingAsync("SafeBrowsing", "false") == "true"
        }, JsonOpts));

        app.MapPost("/api/site-settings", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            if (doc == null) return Results.BadRequest(new { error = "Invalid request." });
            var root = doc.RootElement;
            if (root.TryGetProperty("allowOnly", out var allowOnly) && allowOnly.ValueKind is JsonValueKind.True or JsonValueKind.False)
                await db.SetSettingAsync("SiteAllowOnly", allowOnly.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("safeBrowsing", out var safe) && safe.ValueKind is JsonValueKind.True or JsonValueKind.False)
                await db.SetSettingAsync("SafeBrowsing", safe.GetBoolean() ? "true" : "false");
            return Results.Ok();
        });

        app.MapPost("/api/site-limits", async (HttpContext ctx, SiteLimit limit) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            if (!MonitorAndControl.ScreenTime.SiteBlocking.TryNormalizeHost(limit.Host, out var host))
                return Results.BadRequest(new { error = "Enter a site name such as youtube.com." });
            if (limit.DailyMaxMinutes is < -1 or > 1440)
                return Results.BadRequest(new { error = "Minutes per day must be 0 (block), 1 to 1440, or -1 (always allowed)." });
            var existing = await db.GetSiteLimitsAsync();
            if (existing.Count >= MonitorAndControl.ScreenTime.SiteBlocking.MaxHosts && !existing.Any(r => r.Host == host))
                return Results.BadRequest(new { error = "Too many website rules." });
            limit.Host = host;
            await db.SaveSiteLimitAsync(limit);
            var stillBlocked = await SiteRequestService.AnswerOpenedAsync(db, host, null);
            return Results.Json(new { host, stillBlocked });
        });

        app.MapDelete("/api/site-limits/{host}", async (HttpContext ctx, string host) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            if (!MonitorAndControl.ScreenTime.SiteBlocking.TryNormalizeHost(host, out var clean))
                return Results.BadRequest(new { error = "Invalid site name." });
            await db.DeleteSiteLimitAsync(clean);
            return Results.Ok();
        });

        // What was in the foreground in each hour of a day (apps and websites), for the timeline.
        app.MapGet("/api/activity/day", async (string? date = null) =>
        {
            var day = ParentClock.Today;
            if (!string.IsNullOrWhiteSpace(date) && !DateTime.TryParse(date, out day))
                return Results.BadRequest(new { error = "Invalid date." });
            return Results.Json(await db.GetActivityDayAsync(day.Date), JsonOpts);
        });

        // Foreground browser time per website (host names only), for the History page.
        app.MapGet("/api/usage/sites/history", async (int days = 7, string? from = null, string? to = null) =>
        {
            DateTime startDate, endDate;
            if (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to))
            {
                if (!DateTime.TryParse(from, out startDate) || !DateTime.TryParse(to, out endDate))
                    return Results.BadRequest(new { error = "Invalid date range." });
                startDate = startDate.Date;
                endDate = endDate.Date;
            }
            else
            {
                endDate = ParentClock.Today;
                startDate = endDate.AddDays(-Math.Clamp(days, 1, 366) + 1);
            }
            if (startDate > endDate || (endDate - startDate).TotalDays > 366)
                return Results.BadRequest(new { error = "Invalid date range." });
            return Results.Json(await db.GetSiteUsageRangeAsync(startDate, endDate), JsonOpts);
        });

        // This week compared with last week, per day and per app (also used by the summary email).
        app.MapGet("/api/report/weekly", async (string? end = null) =>
        {
            var endDate = ParentClock.Today;
            if (!string.IsNullOrWhiteSpace(end) && !DateTime.TryParse(end, out endDate))
                return Results.BadRequest(new { error = "Invalid date." });
            endDate = endDate.Date;
            return Results.Json(WeeklyReport.Build(await db.GetUsageRangeAsync(endDate.AddDays(-13), endDate), endDate), JsonOpts);
        });

        app.MapGet("/api/usage/groups/history", async (int days = 7, string? from = null, string? to = null) =>
        {
            DateTime startDate;
            DateTime endDate;
            if (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to))
            {
                if (!DateTime.TryParse(from, out startDate) || !DateTime.TryParse(to, out endDate))
                    return Results.BadRequest(new { error = "Invalid date range." });
                startDate = startDate.Date;
                endDate = endDate.Date;
            }
            else
            {
                days = Math.Clamp(days, 1, 366);
                endDate = ParentClock.Today;
                startDate = endDate.AddDays(-days + 1);
            }
            if (startDate > endDate)
                return Results.BadRequest(new { error = "Start date must be before end date." });
            if ((endDate - startDate).TotalDays > 366)
                return Results.BadRequest(new { error = "History range is limited to 366 days." });
            return Results.Json(await db.GetLimitGroupUsageRangeAsync(startDate, endDate), JsonOpts);
        });

        app.MapDelete("/api/usage/history", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            await db.ClearUsageHistoryAsync();
            enforcer.ClearExceeded();
            return Results.Ok(new { status = "cleared" });
        });

        app.MapPost("/api/actions/pause", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            var minutes = 15;
            if (ctx.Request.ContentLength > 0)
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                if (doc.RootElement.TryGetProperty("minutes", out var mins))
                    minutes = mins.GetInt32();
            }

            if (minutes is < 1 or > 240)
                return Results.BadRequest(new { error = "Pause duration must be between 1 and 240 minutes." });

            var pausedUntil = enforcer.PauseFor(TimeSpan.FromMinutes(minutes));
            return Results.Ok(new { status = "paused", pausedUntil });
        });

        app.MapPost("/api/actions/resume", (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            enforcer.Resume();
            return Results.Ok(new { status = "resumed" });
        });

        app.MapPost("/api/actions/reset-today", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            await usageTracker.ResetTodayAsync();
            enforcer.ClearExceeded();
            return Results.Ok(new { status = "today_reset" });
        });

        // Per-account PC screen-time (enforced by the GameHost service; see ScreenTime/).
        app.MapGet("/api/screen-time/status", () =>
        {
            try
            {
                using var service = new System.ServiceProcess.ServiceController("GameHost");
                if (service.Status != System.ServiceProcess.ServiceControllerStatus.Running)
                    return Results.Ok(new { available = false, error = "The GameHost service is stopped. Screen-time control is unavailable." });
                var path = MonitorAndControl.ScreenTime.ScreenTimeFiles.StatusPath;
                if (!File.Exists(path))
                    return Results.Ok(new { available = false, error = "No screen-time status yet. Update GameHost or check the service log." });
                using var status = JsonDocument.Parse(File.ReadAllText(path));
                return Results.Ok(new { available = true, status = status.RootElement.Clone() });
            }
            catch (Exception ex)
            {
                return Results.Ok(new { available = false, error = "Screen-time control unavailable: " + ex.Message });
            }
        });

        // Remote parents can read accounts and change PC Time with the remote PIN, but only with a
        // valid admin login: a password must exist and the token must check out.
        ScreenTimeEndpoints.Map(app, ctx => _adminPasswordSet && RequireWriteAccess(ctx) == null);

        app.MapPost("/api/actions/block-all", (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            var killed = enforcer.KillRunningTrackedApps();
            return Results.Ok(new { status = "blocked", killed });
        });

        app.MapGet("/api/live", () =>
        {
            var trackingSuspended = tracker.IsUsageTrackingSuspended(out var trackingState);
            return Results.Json(new
            {
                currentApp = tracker.CurrentAppName ?? "None",
                currentProcess = tracker.CurrentProcessName ?? "None",
                isTracking = tracker.CurrentAppName != null,
                enforcementPaused = enforcer.IsPaused,
                pausedUntil = enforcer.PausedUntil,
                trackingSuspended,
                trackingState,
                idleSeconds = (long)tracker.GetIdleDuration().TotalSeconds,
                pauseWhenIdle = tracker.PauseWhenIdle,
                idleThresholdMinutes = tracker.IdleThresholdMinutes,
                diagnostics = tracker.GetTrackingDiagnostics()
            }, JsonOpts);
        });

        app.MapGet("/api/apps", () =>
            Results.Json(tracker.KnownApps, JsonOpts));

        app.MapPost("/api/apps", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var root = doc.RootElement;
            var procName = Clean(root.GetProperty("processName").GetString());
            var appName = Clean(root.GetProperty("appName").GetString());
            var countInBackground = root.TryGetProperty("countInBackground", out var backgroundElement) &&
                backgroundElement.ValueKind is JsonValueKind.True;
            var ignoreOverlayFocus = root.TryGetProperty("ignoreOverlayFocus", out var overlayElement) &&
                overlayElement.ValueKind is JsonValueKind.True;
            if (!IsValidProcessName(procName) || !IsValidAppName(appName))
                return Results.BadRequest(new { error = "Invalid process or app name." });
            tracker.AddKnownApp(procName, appName, countInBackground, ignoreOverlayFocus);
            await db.SaveAppMappingAsync(procName, appName, countInBackground, ignoreOverlayFocus);
            return Results.Ok();
        });

        app.MapDelete("/api/apps/{processName}", async (HttpContext ctx, string processName) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            processName = Clean(processName);
            if (!IsValidProcessName(processName))
                return Results.BadRequest(new { error = "Invalid process name." });

            // Look up the app name before deleting mapping
            var appName = tracker.KnownApps.TryGetValue(processName, out var name)
                ? name : Path.GetFileNameWithoutExtension(processName);
            await db.DeleteAppMappingAsync(processName);
            // Rebuild tracker mappings from config + remaining dynamic
            var config = Program.GetConfig();
            tracker.LoadKnownApps(config.KnownApps);
            var mappings = await db.GetAppMappingsAsync();
            foreach (var m in mappings)
                tracker.AddKnownApp(m.ProcessName, m.AppName, m.CountInBackground, m.IgnoreOverlayFocus);
            var appRemoved = tracker.GetProcessNamesForApp(appName).Length == 0;
            if (appRemoved)
            {
                enforcer.ClearExceeded(appName);
                await db.DeleteAppUsageAsync(appName);
                await db.DeleteLimitRuleAsync(appName);
                await db.RemoveAppFromLimitGroupsAsync(appName);
                await usageTracker.ReloadLimitGroupsAsync();
            }
            return Results.Ok(new { appRemoved });
        });

        app.MapGet("/api/mappings", async () =>
            Results.Json(await db.GetAppMappingsAsync(), JsonOpts));

        app.MapGet("/api/discover", () =>
        {
            var apps = discovery.ScanForApps();
            var knownKeys = new HashSet<string>(tracker.KnownApps.Keys, StringComparer.OrdinalIgnoreCase);
            var result = apps.Where(a => !knownKeys.Contains(a.ProcessName)).ToList();
            return Results.Json(result, JsonOpts);
        });

        app.MapGet("/api/processes", () =>
        {
            try
            {
                var knownKeys = new HashSet<string>(tracker.KnownApps.Keys, StringComparer.OrdinalIgnoreCase);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var result = new List<object>();
                foreach (var process in System.Diagnostics.Process.GetProcesses())
                {
                    try
                    {
                        var name = process.ProcessName + ".exe";
                        if (string.IsNullOrEmpty(process.MainWindowTitle) || knownKeys.Contains(name))
                            continue;
                        if (!seen.Add(name))
                            continue;

                        result.Add(new { name, title = process.MainWindowTitle ?? "", pid = process.Id });
                    }
                    catch (Exception ex)
                    {
                        Logger.Instance.Error($"Failed to inspect process {process.Id}: {ex.Message}");
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }

                return Results.Json(result, JsonOpts);
            }
            catch (Exception ex)
            {
                Logger.Instance.Error($"Failed to enumerate running processes: {ex.Message}");
                return Results.Json(new List<object>(), JsonOpts);
            }
        });

        app.MapGet("/api/limits", async () =>
            Results.Json(await db.GetLimitRulesAsync(), JsonOpts));

        app.MapGet("/api/limit-groups", async () =>
        {
            var groups = await usageTracker.GetLimitGroupsIncludingPendingAsync();
            return Results.Json(groups.Select(group => new
            {
                group.Id,
                group.Name,
                group.DailyMaxMinutes,
                group.Enabled,
                group.AppNames,
                group.TodaySeconds,
                group.UserSid,
                group.Category
            }), JsonOpts);
        });

        app.MapPost("/api/limit-groups", async (HttpContext ctx, AppLimitGroup group) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            group.Name = Clean(group.Name);
            group.AppNames = group.AppNames.Select(Clean)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            group.Category ??= "";
            if (group.Category.Length > 0 && !AppCategories.Names.Contains(group.Category))
                return Results.BadRequest(new { error = "Unknown app category." });
            if (!IsValidAppName(group.Name) || group.DailyMaxMinutes is < 1 or > 1440 || (group.AppNames.Count == 0 && group.Category.Length == 0) ||
                group.AppNames.Count > 100 || group.AppNames.Any(name => !IsValidAppName(name)))
                return Results.BadRequest(new { error = "A group requires a valid name, 1-1440 minutes, and at least one valid app or a category." });
            group.UserSid ??= "";
            if (group.UserSid.Length > 0 && !AccountIdentity.IsValidSid(group.UserSid))
                return Results.BadRequest(new { error = "Choose a Windows account." });

            var groups = await db.GetLimitGroupsAsync();
            if (group.Category.Length > 0 && groups.Any(existing => existing.Id != group.Id && existing.Category == group.Category &&
                    (existing.UserSid.Length == 0 || group.UserSid.Length == 0 || existing.UserSid == group.UserSid)))
                return Results.BadRequest(new { error = "Another group for the same account already covers this category." });
            if (group.Id > 0 && groups.All(existing => existing.Id != group.Id))
                return Results.NotFound(new { error = "Limit group not found." });
            if (groups.Any(existing => existing.Id != group.Id && existing.Name.Equals(group.Name, StringComparison.OrdinalIgnoreCase)))
                return Results.BadRequest(new { error = "A group with this name already exists." });
            // Two groups clash only when some account would be under both (a group for everyone clashes with all).
            var duplicateMember = groups
                .Where(existing => existing.Id != group.Id &&
                    (existing.UserSid.Length == 0 || group.UserSid.Length == 0 || existing.UserSid == group.UserSid))
                .SelectMany(existing => existing.AppNames)
                .FirstOrDefault(member => group.AppNames.Contains(member, StringComparer.OrdinalIgnoreCase));
            if (duplicateMember != null)
                return Results.BadRequest(new { error = $"{duplicateMember} already belongs to another group for the same account." });

            var previousMembers = groups.FirstOrDefault(existing => existing.Id == group.Id)?.AppNames
                ?? new List<string>();
            if (group.Id > 0) enforcer.ClearGroup(group.Id);
            await db.SaveLimitGroupAsync(group);
            await usageTracker.ReloadLimitGroupsAsync();
            foreach (var appName in previousMembers.Concat(group.AppNames).Distinct(StringComparer.OrdinalIgnoreCase))
                enforcer.ClearExceeded(appName);
            return Results.Ok();
        });

        app.MapDelete("/api/limit-groups/{id:int}", async (HttpContext ctx, int id) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            var group = (await db.GetLimitGroupsAsync()).FirstOrDefault(item => item.Id == id);
            if (group == null) return Results.NotFound();
            enforcer.ClearGroup(id);
            await db.DeleteLimitGroupAsync(id);
            await usageTracker.ReloadLimitGroupsAsync();
            foreach (var appName in group.AppNames) enforcer.ClearExceeded(appName);
            return Results.Ok();
        });

        // App categories for category groups: the guess for each app, and the parent's own choice.
        app.MapGet("/api/app-categories", async () =>
        {
            var chosen = await db.GetAppCategoriesAsync();
            var guesses = enforcer.Categories?.Guesses() ?? new Dictionary<string, string>();
            var known = tracker.KnownApps;
            var apps = new HashSet<string>(known.Values, StringComparer.OrdinalIgnoreCase);
            apps.UnionWith(guesses.Keys);
            apps.UnionWith(chosen.Keys);
            apps.UnionWith((await usageTracker.GetTodayUsageIncludingPendingAsync()).Select(u => u.AppName));
            return Results.Json(new
            {
                categories = AppCategories.Names,
                apps = apps.Where(IsValidAppName).OrderBy(a => a, StringComparer.OrdinalIgnoreCase).Take(1000).Select(app => new
                {
                    app,
                    guess = guesses.TryGetValue(app, out var g) ? g
                        : AppCategories.Guess(app, known.FirstOrDefault(k => k.Value.Equals(app, StringComparison.OrdinalIgnoreCase)).Key, null),
                    chosen = chosen.TryGetValue(app, out var c) ? c : null
                })
            }, JsonOpts);
        });

        app.MapPost("/api/app-categories", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            if (doc == null) return Results.BadRequest(new { error = "Invalid request." });
            var root = doc.RootElement;
            var appName = Clean(root.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : "");
            var category = root.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
            if (!IsValidAppName(appName) || (category != "auto" && !AppCategories.IsValid(category)))
                return Results.BadRequest(new { error = "Invalid request." });
            await _homeworkAppsGate.WaitAsync();
            try
            {
                var chosen = await db.GetAppCategoriesAsync();
                if (category == "auto") chosen.Remove(appName);
                else
                {
                    if (chosen.Count >= AppCategories.MaxOverrides && !chosen.ContainsKey(appName))
                        return Results.BadRequest(new { error = "Too many category choices." });
                    chosen[appName] = category;
                }
                await db.SetAppCategoriesAsync(chosen);
                if (enforcer.Categories is { } categories) await categories.ReloadAsync(db);
            }
            finally { _homeworkAppsGate.Release(); }
            enforcer.ClearExceeded(appName);
            return Results.Ok();
        });

        // Without ?sid= the bonus given to everyone; with it, what that Windows account has in total (everyone's plus its own).
        app.MapGet("/api/bonus/today", async (string? sid) =>
        {
            if (string.IsNullOrEmpty(sid))
                return Results.Json(await db.GetTodayBonusTimeAsync(), JsonOpts);
            if (!AccountIdentity.IsValidSid(sid))
                return Results.BadRequest(new { error = "Invalid account." });
            var date = ParentClock.Today.ToString("yyyy-MM-dd");
            return Results.Json((await AccountAllowances.BonusForAccountAsync(db, sid))
                .Select(b => new AppBonusTime { AppName = b.Key, Date = date, BonusMinutes = b.Value }), JsonOpts);
        });

        app.MapPost("/api/bonus", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            string appName = "";
            string userSid = "";
            var minutes = 0;
            if (ctx.Request.ContentLength > 0)
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var root = doc.RootElement;
                if (root.TryGetProperty("appName", out var app))
                    appName = Clean(app.GetString());
                if (root.TryGetProperty("minutes", out var mins))
                    minutes = mins.GetInt32();
                // Empty = a bonus for every Windows account; otherwise only for this one.
                if (root.TryGetProperty("userSid", out var sidElement) && sidElement.ValueKind == JsonValueKind.String)
                    userSid = sidElement.GetString() ?? "";
            }

            if (!IsValidAppName(appName) || minutes is < 1 or > 240)
                return Results.BadRequest(new { error = "Bonus time requires a valid app name and 1-240 minutes." });
            if (userSid.Length > 0 && !AccountIdentity.IsValidSid(userSid))
                return Results.BadRequest(new { error = "Choose a Windows account." });

            if (!await HasLimitForAsync(db, appName, userSid))
                return Results.BadRequest(new { error = "Bonus time can only be granted to apps with a limit." });
            // While limits count for the whole PC, extra time is shared, whoever it was meant for.
            if (!await db.IsSharedLimitsPerAccountActiveAsync()) userSid = "";

            var totalBonusMinutes = userSid.Length > 0
                ? await db.AddUserBonusMinutesAsync(userSid, appName, minutes)
                : await db.AddTodayBonusMinutesAsync(appName, minutes);
            enforcer.ClearExceeded(appName);
            Logger.Instance.Warn($"Bonus time granted: {appName} +{minutes} min today ({totalBonusMinutes} min total{(userSid.Length > 0 ? $", account {userSid}" : ", everyone")})");
            return Results.Ok(new { status = "granted", appName, bonusMinutes = totalBonusMinutes });
        });

        app.MapPost("/api/bonus/until-bedtime", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            string appName = "";
            string userSid = "";
            if (ctx.Request.ContentLength > 0)
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                if (doc.RootElement.TryGetProperty("appName", out var app))
                    appName = Clean(app.GetString());
                if (doc.RootElement.TryGetProperty("userSid", out var sidElement) && sidElement.ValueKind == JsonValueKind.String)
                    userSid = sidElement.GetString() ?? "";
            }

            if (!IsValidAppName(appName))
                return Results.BadRequest(new { error = "A valid app name is required." });
            if (userSid.Length > 0 && !AccountIdentity.IsValidSid(userSid))
                return Results.BadRequest(new { error = "Choose a Windows account." });

            var limit = userSid.Length > 0
                ? (await db.GetUserLimitRulesAsync(userSid)).FirstOrDefault(l => l.Enabled && l.AppName.Equals(appName, StringComparison.OrdinalIgnoreCase))
                : null;
            var ownLimit = limit != null;
            limit ??= (await db.GetLimitRulesAsync()).FirstOrDefault(l => l.AppName.Equals(appName, StringComparison.OrdinalIgnoreCase));
            if (limit == null)
                return Results.BadRequest(new { error = "Bonus time can only be granted to apps with a limit." });
            // An account's own limit counts its own time; a limit for everyone does so only when the parent chose
            // "for each account". While limits count for the whole PC, extra time is shared.
            var perAccount = await db.IsSharedLimitsPerAccountActiveAsync();
            var countAccount = userSid.Length > 0 && (perAccount || ownLimit);
            var bonusSid = perAccount ? userSid : "";

            var now = ParentClock.Now;
            var rules = await scheduler.GetRulesAsync();
            // The schedule rules for everyone, and for the chosen account, bound how far the extra time may reach.
            var allowedUntil = SchedulerService.GetCurrentAllowedWindowEnd(rules.Where(r => string.IsNullOrEmpty(r.UserSid) || r.UserSid == userSid), appName, now)
                ?? now.Date.AddDays(1);
            if (allowedUntil <= now)
                return Results.BadRequest(new { error = "No remaining allowed time today." });

            // For one account: its own time and bonus. For everyone: enough for the busiest account.
            long usageSeconds;
            int currentBonus;
            if (countAccount)
            {
                usageSeconds = (await db.GetUserAppUsageTodayAsync(userSid)).GetValueOrDefault(appName);
                currentBonus = (await AccountAllowances.BonusForAccountAsync(db, userSid)).GetValueOrDefault(appName);
            }
            else
            {
                usageSeconds = await db.GetAppTodaySecondsAsync(appName);
                currentBonus = await db.GetTodayBonusMinutesAsync(appName);
            }
            var currentAllowanceMinutes = limit.DailyMaxMinutes + currentBonus;
            var desiredAllowanceMinutes = (int)Math.Ceiling((usageSeconds + (allowedUntil - now).TotalSeconds) / 60.0);
            var minutesToAdd = Math.Clamp(desiredAllowanceMinutes - currentAllowanceMinutes, 1, 720);

            var totalBonusMinutes = bonusSid.Length > 0
                ? await db.AddUserBonusMinutesAsync(bonusSid, appName, minutesToAdd)
                : await db.AddTodayBonusMinutesAsync(appName, minutesToAdd);
            enforcer.ClearExceeded(appName);
            Logger.Instance.Warn($"Bonus time granted until bedtime: {appName} +{minutesToAdd} min today ({totalBonusMinutes} min total{(bonusSid.Length > 0 ? $", account {bonusSid}" : ", everyone")}, until {allowedUntil:g})");
            return Results.Ok(new
            {
                status = "granted",
                appName,
                addedMinutes = minutesToAdd,
                bonusMinutes = totalBonusMinutes,
                allowedUntil
            });
        });

        app.MapPost("/api/limits", async (HttpContext ctx, AppLimitRule limit) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            limit.AppName = Clean(limit.AppName);
            if (!IsValidAppName(limit.AppName) || limit.DailyMaxMinutes is < 1 or > 1440)
                return Results.BadRequest(new { error = "Limit must have a valid app name and 1-1440 minutes." });
            enforcer.ClearExceeded(limit.AppName);
            await db.SaveLimitRuleAsync(limit);
            return Results.Ok();
        });

        app.MapDelete("/api/limits/{appName}", async (HttpContext ctx, string appName) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            appName = Clean(appName);
            if (!IsValidAppName(appName))
                return Results.BadRequest(new { error = "Invalid app name." });
            enforcer.ClearExceeded(appName);
            await db.DeleteLimitRuleAsync(appName);
            return Results.Ok();
        });

        app.MapGet("/api/schedule", async () =>
            Results.Json(await db.GetScheduleRulesAsync(), JsonOpts));

        app.MapPost("/api/schedule", async (HttpContext ctx, ScheduleRule rule) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            if (!NormalizeScheduleRule(rule))
                return Results.BadRequest(new { error = "Invalid schedule rule." });
            await db.SaveScheduleRuleAsync(rule);
            scheduler.InvalidateCache();
            return Results.Ok();
        });

        app.MapPut("/api/schedule", async (HttpContext ctx, ScheduleRule rule) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            if (!NormalizeScheduleRule(rule))
                return Results.BadRequest(new { error = "Invalid schedule rule." });
            await db.UpdateScheduleRuleAsync(rule);
            scheduler.InvalidateCache();
            return Results.Ok();
        });

        app.MapDelete("/api/schedule/{id}", async (HttpContext ctx, int id) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            if (id <= 0)
                return Results.BadRequest(new { error = "Invalid schedule id." });
            await db.DeleteScheduleRuleAsync(id);
            scheduler.InvalidateCache();
            return Results.Ok();
        });

        app.MapGet("/api/settings", async (HttpContext ctx) =>
        {
            var killDelay = await db.GetKillDelayAsync();
            var showWarning = await db.GetShowWarningAsync();
            var webhookUrl = await db.GetSettingAsync("WebhookUrl", "");
            var warningMessage = await db.GetWarningMessageAsync();
            var emailAddress = await db.GetSettingAsync("EmailAddress", "");
            var emailAllowedSender = await db.GetSettingAsync("EmailAllowedSender", emailAddress);
            var emailNotifyEnabled = await db.GetSettingAsync("EmailNotifyEnabled", "false");
            var emailBreachNotifyEnabled = await db.GetSettingAsync("EmailBreachNotifyEnabled", emailNotifyEnabled);
            var emailKillNotifyEnabled = await db.GetSettingAsync("EmailKillNotifyEnabled", emailNotifyEnabled);
            var emailStartNotifyEnabled = await db.GetSettingAsync("EmailStartNotifyEnabled", "false");
            var emailControlEnabled = await db.GetSettingAsync("EmailControlEnabled", "false");
            var emailDeviceId = await db.GetSettingAsync("EmailDeviceId", Environment.MachineName);
            var uiLanguage = await db.GetSettingAsync("UiLanguage", "en");
            var pauseTrackingWhenIdle = await db.GetSettingAsync("PauseTrackingWhenIdle", "false");
            var idleThresholdMinutes = await db.GetSettingAsync("IdleThresholdMinutes", "10");
            var summaryEnabled = await db.GetSettingAsync("SummaryEnabled", "false");
            var summaryFrequency = await db.GetSettingAsync("SummaryFrequency", "weekly");
            var summaryTime = await db.GetSettingAsync("SummaryTime", "18:00");
            var summaryWeeklyDay = await db.GetSettingAsync("SummaryWeeklyDay", "0");
            var summaryMonthlyDay = await db.GetSettingAsync("SummaryMonthlyDay", "1");
            var tamperAlertsEnabled = await db.GetSettingAsync("TamperAlertsEnabled", "false");
            var trackWebsites = await db.GetSettingAsync("TrackWebsites", "true");
            var config = Program.GetConfig();
            var (hotKeyModifiers, hotKeyKey) = await Program.GetDashboardHotKeySettings(config);
            var hostname = Environment.MachineName;
            var localIps = System.Net.Dns.GetHostEntry(hostname).AddressList
                .Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                .Select(a => a.ToString())
                .ToArray();
            return Results.Json(new
            {
                killDelay,
                showWarning,
                webhookUrl,
                warningMessage,
                emailAddress,
                emailAllowedSender,
                hostname,
                localIps,
                autoStart = Program.GetAutoStart(),
                emailNotifyEnabled = emailNotifyEnabled == "true",
                emailBreachNotifyEnabled = emailBreachNotifyEnabled == "true",
                emailKillNotifyEnabled = emailKillNotifyEnabled == "true",
                emailStartNotifyEnabled = emailStartNotifyEnabled == "true",
                emailControlEnabled = emailControlEnabled == "true",
                emailDeviceId = EmailService.NormalizeDeviceId(emailDeviceId),
                uiLanguage,
                pauseTrackingWhenIdle = pauseTrackingWhenIdle == "true",
                idleThresholdMinutes = int.TryParse(idleThresholdMinutes, out var idleMinutes) ? idleMinutes : 10,
                summaryEnabled = summaryEnabled == "true",
                summaryFrequency,
                summaryTime,
                summaryWeeklyDay = int.TryParse(summaryWeeklyDay, out var weeklyDay) ? weeklyDay : 0,
                summaryMonthlyDay = int.TryParse(summaryMonthlyDay, out var monthlyDay) ? monthlyDay : 1,
                tamperAlertsEnabled = tamperAlertsEnabled == "true",
                trackWebsites = trackWebsites == "true",
                hotKeyModifiers,
                hotKeyKey,
                hotKey = $"{hotKeyModifiers}+{hotKeyKey}",
                remoteDashboardEnabled = config.EnableRemoteDashboard,
                adminPasswordSet = _adminPasswordSet,
                dashboardTokenRequired = _adminPasswordSet || !IsLocalRequest(ctx)
            }, JsonOpts);
        });

        app.MapPost("/api/settings", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
            var root = doc.RootElement;
            if (root.TryGetProperty("killDelay", out var kd))
            {
                var killDelay = kd.GetInt32();
                if (killDelay is < 5 or > 300)
                    return Results.BadRequest(new { error = "Kill delay must be between 5 and 300 seconds." });
                await db.SetKillDelayAsync(killDelay);
            }
            if (root.TryGetProperty("showWarning", out var sw))
                await db.SetShowWarningAsync(sw.GetBoolean());
            if (root.TryGetProperty("webhookUrl", out var wh))
            {
                var webhookUrl = Clean(wh.GetString());
                if (!string.IsNullOrEmpty(webhookUrl) && !IsHttpUrl(webhookUrl))
                    return Results.BadRequest(new { error = "Webhook URL must be http or https." });
                await db.SetSettingAsync("WebhookUrl", webhookUrl);
                notifier.InvalidateCache();
            }
            if (root.TryGetProperty("warningMessage", out var wm))
            {
                var message = Clean(wm.GetString());
                if (message.Length > 200)
                    return Results.BadRequest(new { error = "Warning message is too long." });
                await db.SetWarningMessageAsync(message);
            }
            if (root.TryGetProperty("emailAddress", out var ea))
            {
                var emailAddress = Clean(ea.GetString());
                if (!string.IsNullOrEmpty(emailAddress) && !IsValidEmail(emailAddress))
                    return Results.BadRequest(new { error = "Invalid email address." });
                await db.SetSettingAsync("EmailAddress", emailAddress);
            }
            if (root.TryGetProperty("emailPassword", out var ep))
            {
                var password = (ep.GetString() ?? "").Replace(" ", "");
                if (password.Length > 0)
                    await db.SetSettingAsync("EmailPassword", SecretProtector.Protect(password));
            }
            if (root.TryGetProperty("emailAllowedSender", out var eas))
            {
                var allowedSender = Clean(eas.GetString());
                if (!string.IsNullOrEmpty(allowedSender) && !IsValidEmailList(allowedSender))
                    return Results.BadRequest(new { error = "Invalid allowed sender email address list." });
                await db.SetSettingAsync("EmailAllowedSender", allowedSender);
            }
            if (root.TryGetProperty("emailNotifyEnabled", out var en))
            {
                var legacyValue = en.GetBoolean() ? "true" : "false";
                await db.SetSettingAsync("EmailNotifyEnabled", legacyValue);
                if (!root.TryGetProperty("emailBreachNotifyEnabled", out _))
                    await db.SetSettingAsync("EmailBreachNotifyEnabled", legacyValue);
                if (!root.TryGetProperty("emailKillNotifyEnabled", out _))
                    await db.SetSettingAsync("EmailKillNotifyEnabled", legacyValue);
            }
            if (root.TryGetProperty("emailBreachNotifyEnabled", out var breachNotify))
                await db.SetSettingAsync("EmailBreachNotifyEnabled", breachNotify.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("emailKillNotifyEnabled", out var killNotify))
                await db.SetSettingAsync("EmailKillNotifyEnabled", killNotify.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("emailStartNotifyEnabled", out var esn))
                await db.SetSettingAsync("EmailStartNotifyEnabled", esn.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("emailControlEnabled", out var ec))
                await db.SetSettingAsync("EmailControlEnabled", ec.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("emailDeviceId", out var edi))
            {
                var deviceId = EmailService.NormalizeDeviceId(Clean(edi.GetString()));
                if (deviceId.Length is < 1 or > 40)
                    return Results.BadRequest(new { error = "Email device ID must be 1-40 letters, numbers, dots, dashes, or underscores." });
                await db.SetSettingAsync("EmailDeviceId", deviceId);
            }
            if (root.TryGetProperty("uiLanguage", out var lang))
            {
                var language = Clean(lang.GetString()).ToLowerInvariant();
                if (!AllowedLanguages.Contains(language))
                    return Results.BadRequest(new { error = "Unsupported language." });
                await db.SetSettingAsync("UiLanguage", language);
                await ScreenTimeClient.PublishLanguageAsync(language);
            }
            if (root.TryGetProperty("pauseTrackingWhenIdle", out var pauseIdle))
                await db.SetSettingAsync("PauseTrackingWhenIdle", pauseIdle.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("idleThresholdMinutes", out var idleThreshold))
            {
                var minutes = idleThreshold.GetInt32();
                if (minutes is < 1 or > 240)
                    return Results.BadRequest(new { error = "Idle threshold must be between 1 and 240 minutes." });
                await db.SetSettingAsync("IdleThresholdMinutes", minutes.ToString());
            }
            var savedPauseWhenIdle = await db.GetSettingAsync("PauseTrackingWhenIdle", "false");
            var savedIdleThreshold = await db.GetSettingAsync("IdleThresholdMinutes", "10");
            tracker.ConfigureIdleTracking(
                savedPauseWhenIdle == "true",
                int.TryParse(savedIdleThreshold, out var savedIdleMinutes) ? savedIdleMinutes : 10);
            if (root.TryGetProperty("summaryEnabled", out var summaryEnabled))
                await db.SetSettingAsync("SummaryEnabled", summaryEnabled.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("summaryFrequency", out var summaryFrequency))
            {
                var frequency = Clean(summaryFrequency.GetString()).ToLowerInvariant();
                if (frequency is not ("daily" or "weekly" or "monthly"))
                    return Results.BadRequest(new { error = "Summary frequency must be daily, weekly, or monthly." });
                await db.SetSettingAsync("SummaryFrequency", frequency);
            }
            if (root.TryGetProperty("summaryTime", out var summaryTime))
            {
                var value = Clean(summaryTime.GetString());
                if (!TimeSpan.TryParse(value, out var parsedTime) || parsedTime < TimeSpan.Zero || parsedTime >= TimeSpan.FromDays(1))
                    return Results.BadRequest(new { error = "Invalid summary time." });
                await db.SetSettingAsync("SummaryTime", value);
            }
            if (root.TryGetProperty("summaryWeeklyDay", out var summaryWeeklyDay))
            {
                var value = summaryWeeklyDay.GetInt32();
                if (value is < 0 or > 6) return Results.BadRequest(new { error = "Invalid weekly summary day." });
                await db.SetSettingAsync("SummaryWeeklyDay", value.ToString());
            }
            if (root.TryGetProperty("summaryMonthlyDay", out var summaryMonthlyDay))
            {
                var value = summaryMonthlyDay.GetInt32();
                if (value is < 1 or > 31) return Results.BadRequest(new { error = "Invalid monthly summary day." });
                await db.SetSettingAsync("SummaryMonthlyDay", value.ToString());
            }
            if (root.TryGetProperty("trackWebsites", out var trackSites))
                await db.SetSettingAsync("TrackWebsites", trackSites.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("tamperAlertsEnabled", out var tamperEnabled))
                await db.SetSettingAsync("TamperAlertsEnabled", tamperEnabled.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("hotKeyModifiers", out var hkm) || root.TryGetProperty("hotKeyKey", out var hkk))
            {
                var config = Program.GetConfig();
                var currentHotKey = await Program.GetDashboardHotKeySettings(config);
                var modifiers = root.TryGetProperty("hotKeyModifiers", out hkm)
                    ? Clean(hkm.GetString())
                    : currentHotKey.Modifiers;
                var key = root.TryGetProperty("hotKeyKey", out hkk)
                    ? Clean(hkk.GetString())
                    : currentHotKey.Key;

                if (!HotKeyService.TryParseHotKey(modifiers, key, out _, out _, out var normalizedModifiers, out var normalizedKey, out var hotKeyError))
                    return Results.BadRequest(new { error = hotKeyError });

                if (!await Program.UpdateDashboardHotKeyAsync(normalizedModifiers, normalizedKey))
                    return Results.BadRequest(new { error = "Could not register that hotkey. It may already be used by Windows or another app." });

                await db.SetSettingAsync("HotKeyModifiers", normalizedModifiers);
                await db.SetSettingAsync("HotKeyKey", normalizedKey);
            }
            if (root.TryGetProperty("autoStart", out var asv))
                Program.SetAutoStart(asv.GetBoolean());
            // Always reload email config after save
            await emailService.LoadSettingsAsync();
            if (emailService.IsEnabled) emailService.StartPolling(); else emailService.StopPolling();
            await Program.ReloadParentReportingAsync();
            return Results.Ok();
        });

        // "Ask to open this site": requests waiting for an answer. Allowing one is saving a website rule
        // (which answers it); declining needs no rule.
        app.MapGet("/api/site-requests", async () =>
            Results.Json((await db.GetSiteRequestsAsync()).Select(r => new { r.Id, r.UserSid, r.Account, r.Host, r.CreatedUtc }), JsonOpts));

        app.MapPost("/api/site-requests/{id}/decline", async (HttpContext ctx, string id) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            return await db.AnswerSiteRequestAsync(id, allowed: false) ? Results.Ok() : Results.BadRequest(new { error = "This request was already answered." });
        });

        // Apps that are never closed (schedule, limits, homework mode, Block now, new-program checks).
        app.MapGet("/api/always-allowed", async () => Results.Json(new { apps = await db.GetAlwaysAllowedAppsAsync() }, JsonOpts));

        app.MapPost("/api/always-allowed/add", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            var name = doc != null && doc.RootElement.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.String ? Clean(a.GetString()) : "";
            if (!IsValidAppName(name)) return Results.BadRequest(new { error = "The app name is not valid." });
            await _homeworkAppsGate.WaitAsync();
            try
            {
                var apps = await db.GetAlwaysAllowedAppsAsync();
                if (apps.Count >= 100) return Results.BadRequest(new { error = "Up to 100 apps." });
                if (!apps.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase))) { apps.Add(name); await db.SetAlwaysAllowedAppsAsync(apps); }
                enforcer.SetAlwaysAllowed(apps);
            }
            finally { _homeworkAppsGate.Release(); }
            return Results.Ok();
        });

        app.MapDelete("/api/always-allowed/{name}", async (HttpContext ctx, string name) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            name = Clean(name);
            await _homeworkAppsGate.WaitAsync();
            try
            {
                var apps = await db.GetAlwaysAllowedAppsAsync();
                apps.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
                await db.SetAlwaysAllowedAppsAsync(apps);
                enforcer.SetAlwaysAllowed(apps);
            }
            finally { _homeworkAppsGate.Release(); }
            return Results.Ok();
        });

        // Windows accounts the app limits, groups, schedule and homework app closing do not apply to.
        app.MapGet("/api/limit-exempt", async () => Results.Json(new { accounts = await db.GetExemptAccountsAsync() }, JsonOpts));

        app.MapPost("/api/limit-exempt", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            if (doc == null || !doc.RootElement.TryGetProperty("accounts", out var list) || list.ValueKind != JsonValueKind.Array)
                return Results.BadRequest(new { error = "Choose the accounts." });
            var sids = new List<string>();
            foreach (var item in list.EnumerateArray())
            {
                var sid = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (!AccountIdentity.IsValidSid(sid)) return Results.BadRequest(new { error = "Choose Windows accounts only." });
                sids.Add(sid!);
            }
            if (sids.Count > 50) return Results.BadRequest(new { error = "Up to 50 accounts." });
            await db.SetExemptAccountsAsync(sids);
            await AccountExemption.RefreshAsync(db);
            enforcer.ClearExceeded();
            return Results.Ok();
        });

        // How limits set for everyone are counted: for the whole PC (default) or for each Windows account.
        // `pending` is true while a switch to "each account" waits for the next day.
        app.MapGet("/api/limits/count-mode", async () => Results.Json(new
        {
            perAccount = await db.GetSharedLimitsPerAccountAsync(),
            pending = await db.GetSharedLimitsPerAccountAsync() && !await db.IsSharedLimitsPerAccountActiveAsync()
        }, JsonOpts));

        app.MapPost("/api/limits/count-mode", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            if (doc == null || !doc.RootElement.TryGetProperty("perAccount", out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return Results.BadRequest(new { error = "Invalid request." });
            await db.SetSharedLimitsPerAccountAsync(value.GetBoolean());
            enforcer.ClearExceeded();
            return Results.Ok();
        });

        // "New programs need my OK": turning it on and keeping a program blocked only restrict, so they need no
        // approval. Turning it off and allowing a program go through PC Time's approval (UAC or remote PIN).
        app.MapPost("/api/programs/on", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            return await SendProgramsAsync(new ScreenTimeRequest { Command = "programs-on" }, ctx);
        });

        app.MapPost("/api/programs/block", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            var name = doc != null && doc.RootElement.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            if (MonitorAndControl.ScreenTime.ProgramApprovals.Key(name) is not { } key) return Results.BadRequest(new { error = "Invalid program." });
            return await SendProgramsAsync(new ScreenTimeRequest { Command = "program-block", ProgramName = key }, ctx);
        });

        // Homework mode: the apps closed while it is on, and starting it. Ending it early needs the parent's approval (PC Time page).
        app.MapGet("/api/homework", async () =>
        {
            var state = HomeworkState.Read();
            var active = HomeworkState.IsActive(state, DateTimeOffset.UtcNow);
            var allowedSites = (await db.GetSiteLimitsAsync()).Count(r => r.Enabled && r.DailyMaxMinutes != 0);
            return Results.Json(new { active, untilUtc = active ? state!.UntilUtc : null, apps = await db.GetHomeworkAppsAsync(), allowedSites }, JsonOpts);
        });

        app.MapPost("/api/homework/apps", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            if (doc == null || !doc.RootElement.TryGetProperty("apps", out var list) || list.ValueKind != JsonValueKind.Array)
                return Results.BadRequest(new { error = "Invalid request." });
            var apps = list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => Clean(e.GetString()))
                .Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
            if (apps.Any(a => !IsValidAppName(a))) return Results.BadRequest(new { error = "One of the app names is not valid." });
            await db.SetHomeworkAppsAsync(apps);
            return Results.Ok();
        });

        app.MapPost("/api/homework/apps/add", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            var name = doc != null && doc.RootElement.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.String ? Clean(a.GetString()) : "";
            if (!IsValidAppName(name)) return Results.BadRequest(new { error = "The app name is not valid." });
            await _homeworkAppsGate.WaitAsync();
            try
            {
                var apps = await db.GetHomeworkAppsAsync();
                if (apps.Count >= 100) return Results.BadRequest(new { error = "Up to 100 apps." });
                if (!apps.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase))) { apps.Add(name); await db.SetHomeworkAppsAsync(apps); }
            }
            finally { _homeworkAppsGate.Release(); }
            return Results.Ok();
        });

        app.MapDelete("/api/homework/apps/{name}", async (HttpContext ctx, string name) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            name = Clean(name);
            await _homeworkAppsGate.WaitAsync();
            try
            {
                var apps = await db.GetHomeworkAppsAsync();
                apps.RemoveAll(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
                await db.SetHomeworkAppsAsync(apps);
            }
            finally { _homeworkAppsGate.Release(); }
            return Results.Ok();
        });

        app.MapPost("/api/homework/start", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            if (doc == null || !doc.RootElement.TryGetProperty("minutes", out var m) || m.ValueKind != JsonValueKind.Number || !m.TryGetInt32(out var minutes)
                || minutes < HomeworkState.MinMinutes || minutes > HomeworkState.MaxMinutes)
                return Results.BadRequest(new { error = "Choose between 10 and 240 minutes." });
            try
            {
                var reply = await ScreenTimeClient.SendAsync(new ScreenTimeRequest { Command = "homework-start", HomeworkMinutes = minutes }, ctx.RequestAborted);
                return reply.Ok ? Results.Json(reply.Data) : Results.Json(new { error = reply.Error }, statusCode: 400);
            }
            catch { return Results.Json(new { error = "The screen-time service is unavailable." }, statusCode: 503); }
        });

        // Phone notifications (ntfy or Telegram). The Telegram token is stored protected and never sent back.
        app.MapGet("/api/settings/push", async () => Results.Json(new
        {
            provider = await db.GetSettingAsync("PushProvider", ""),
            ntfyServer = await db.GetSettingAsync("PushNtfyServer", PushSender.DefaultNtfyServer),
            ntfyTopic = await db.GetSettingAsync("PushNtfyTopic", ""),
            telegramChatId = await db.GetSettingAsync("PushTelegramChatId", ""),
            telegramTokenSet = !string.IsNullOrEmpty(await db.GetSettingAsync("PushTelegramToken", "")),
            dashboardUrl = await db.GetSettingAsync("PublicDashboardUrl", ""),
            newAppAlerts = await db.GetSettingAsync("NewAppAlertsEnabled", "true") == "true",
            heartbeatUrl = await db.GetSettingAsync("HeartbeatUrl", ""),
            heartbeat = ReadHeartbeatStatus()
        }, JsonOpts));

        app.MapPost("/api/settings/push", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            using var doc = await TryParseBodyAsync(ctx);
            if (doc == null) return Results.BadRequest(new { error = "Invalid request." });
            var root = doc.RootElement;
            string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";
            var provider = Text("provider");
            var server = Text("ntfyServer");
            if (server.Length == 0) server = PushSender.DefaultNtfyServer;
            var topic = Text("ntfyTopic");
            var chat = Text("telegramChatId");
            var token = Text("telegramToken");
            if (provider == "telegram" && token.Length == 0)
                token = SecretProtector.Unprotect(await db.GetSettingAsync("PushTelegramToken", ""));
            var problem = PushSender.Validate(provider, server, topic, token, chat);
            if (problem != null) return Results.BadRequest(new { error = problem });
            var hasDashboardUrl = root.TryGetProperty("dashboardUrl", out _);
            var dashboardUrl = hasDashboardUrl ? Text("dashboardUrl") : "";
            if (hasDashboardUrl && dashboardUrl.Length > 0 && (dashboardUrl.Length > 200 || PushSender.BuildLink(dashboardUrl, "live") == null))
                return Results.BadRequest(new { error = "The dashboard address must start with http:// or https://, for example http://my-pc:5000." });
            await db.SetSettingAsync("PushProvider", provider);
            await db.SetSettingAsync("PushNtfyServer", server);
            await db.SetSettingAsync("PushNtfyTopic", topic);
            await db.SetSettingAsync("PushTelegramChatId", chat);
            if (token.Length > 0) await db.SetSettingAsync("PushTelegramToken", SecretProtector.Protect(token));
            if (hasDashboardUrl) await db.SetSettingAsync("PublicDashboardUrl", dashboardUrl);
            if (root.TryGetProperty("newAppAlerts", out var na) && na.ValueKind is JsonValueKind.True or JsonValueKind.False)
                await db.SetSettingAsync("NewAppAlertsEnabled", na.GetBoolean() ? "true" : "false");
            if (root.TryGetProperty("heartbeatUrl", out _))
            {
                var heartbeat = Text("heartbeatUrl");
                if (!Heartbeat.IsValidUrl(heartbeat))
                    return Results.BadRequest(new { error = "The check-in address must be an https address on the internet, such as https://hc-ping.com/..." });
                await db.SetSettingAsync("HeartbeatUrl", heartbeat);
                try { await ScreenTimeClient.SendAsync(new ScreenTimeRequest { Command = "set-heartbeat", HeartbeatUrl = heartbeat }, ctx.RequestAborted); }
                catch { /* sent again by the regular check */ }
            }
            return Results.Ok();
        });

        app.MapPost("/api/settings/push-test", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            return await notifier.TestPushAsync()
                ? Results.Ok(new { status = "test_sent" })
                : Results.BadRequest(new { error = "The test message could not be delivered. Check the settings and that the phone app is subscribed." });
        });

        // Other PCs running DeviceMon: only names and addresses, so this page can link to each one's own
        // dashboard. No passwords are kept here, because this PC belongs to the child.
        app.MapGet("/api/other-pcs", async () =>
        {
            try { return Results.Json(JsonSerializer.Deserialize<List<OtherPc>>(await db.GetSettingAsync("OtherPcs", "[]")) ?? new(), JsonOpts); }
            catch { return Results.Json(new List<OtherPc>(), JsonOpts); }
        });

        app.MapPost("/api/other-pcs", async (HttpContext ctx, OtherPc pc) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            pc.Name = Clean(pc.Name);
            pc.Url = Clean(pc.Url);
            if (pc.Name.Length is 0 or > 40 || !IsHttpUrl(pc.Url) || pc.Url.Length > 300)
                return Results.BadRequest(new { error = "Enter a short name and the full address of the other PC's dashboard, for example http://kids-pc:5000." });
            List<OtherPc> list;
            try { list = JsonSerializer.Deserialize<List<OtherPc>>(await db.GetSettingAsync("OtherPcs", "[]")) ?? new(); } catch { list = new(); }
            list.RemoveAll(x => x.Name.Equals(pc.Name, StringComparison.OrdinalIgnoreCase));
            if (list.Count >= 10) return Results.BadRequest(new { error = "Up to 10 PCs." });
            list.Add(pc);
            await db.SetSettingAsync("OtherPcs", JsonSerializer.Serialize(list));
            return Results.Ok();
        });

        app.MapDelete("/api/other-pcs/{name}", async (HttpContext ctx, string name) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            List<OtherPc> list;
            try { list = JsonSerializer.Deserialize<List<OtherPc>>(await db.GetSettingAsync("OtherPcs", "[]")) ?? new(); } catch { list = new(); }
            list.RemoveAll(x => x.Name.Equals(Clean(name), StringComparison.OrdinalIgnoreCase));
            await db.SetSettingAsync("OtherPcs", JsonSerializer.Serialize(list));
            return Results.Ok();
        });

        app.MapPost("/api/settings/webhook-test", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            await notifier.TestWebhookAsync();
            return Results.Ok(new { status = "test_sent" });
        });

        app.MapPost("/api/settings/email-test", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            string? emailAddress = null;
            string? emailPassword = null;
            if (ctx.Request.ContentLength > 0)
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var root = doc.RootElement;
                if (root.TryGetProperty("emailAddress", out var ea))
                    emailAddress = ea.GetString();
                if (root.TryGetProperty("emailPassword", out var ep))
                    emailPassword = ep.GetString();
            }

            var result = await emailService.TestEmailAsync(emailAddress, emailPassword);
            if (result == null)
                return Results.Ok(new { status = "test_sent" });
            return Results.Json(new { status = "error", error = result }, statusCode: 500);
        });

        app.MapPost("/api/settings/email-start-test", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            var result = await emailService.TestStartEmailAsync();
            if (result == null)
                return Results.Ok(new { status = "test_sent" });
            return Results.Json(new { status = "error", error = result }, statusCode: 500);
        });

        app.MapPost("/api/settings/email-start-reset", (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            emailService.ResetStartEmailMarkers();
            return Results.Ok(new { status = "reset" });
        });

        app.MapGet("/api/settings/update-status", (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            var statusPath = Path.Combine(AppContext.BaseDirectory, "update-status.json");
            var logPath = Path.Combine(AppContext.BaseDirectory, "update.log");
            if (!File.Exists(statusPath))
                return Results.Ok(new
                {
                    status = "none",
                    message = "No update has been recorded yet.",
                    logPath,
                    logTail = ReadLogTail(logPath, 20)
                });

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(statusPath));
                var root = doc.RootElement;
                return Results.Ok(new
                {
                    // The updater writes PascalCase, the dashboard camelCase: read either.
                    status = DiagnosticsService.GetString(root, "status") ?? "unknown",
                    source = DiagnosticsService.GetString(root, "source") ?? "",
                    startedAt = DiagnosticsService.GetString(root, "startedAt") ?? "",
                    finishedAt = DiagnosticsService.GetString(root, "finishedAt") ?? "",
                    message = DiagnosticsService.GetString(root, "message") ?? "",
                    logPath = DiagnosticsService.GetString(root, "logPath") ?? logPath,
                    logTail = ReadLogTail(logPath, 20)
                });
            }
            catch (Exception ex)
            {
                return Results.Ok(new
                {
                    status = "unknown",
                    message = "Could not read update status: " + ex.Message,
                    logPath,
                    logTail = ReadLogTail(logPath, 20)
                });
            }
        });

        app.MapPost("/api/settings/update", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            // Protected (Program Files) installs update via the SYSTEM watchdog using a
            // pre-configured trusted source: the standard-user dashboard can't write to
            // Program Files, and letting it hand SYSTEM an arbitrary source would be a
            // privilege-escalation hole. We only queue a trigger; the source is fixed.
            if (GetUpdateChannelMode() == "system")
            {
                try
                {
                    var triggerPath = Path.Combine(AppPaths.DataDir, "update.trigger");
                    await File.WriteAllTextAsync(triggerPath, DateTimeOffset.Now.ToString("O"));
                    Logger.Instance.Warn("Dashboard queued a SYSTEM update via the watchdog.");
                    return Results.Ok(new { status = "update_queued", mode = "system" });
                }
                catch (Exception ex)
                {
                    return Results.Json(new { error = "Could not queue update: " + ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
                }
            }

            // The built-in updater below writes into the app folder. On a protected install
            // (and with no trusted source for the service) that can only fail with "access
            // denied" after stopping the app, so refuse up front with an explanation.
            if (DiagnosticsService.IsInstallFolderProtected())
                return Results.Json(new
                {
                    error = "This is a protected install: the dashboard cannot write to the app folder. Updates run through the GameHost service. Re-run install.ps1 as administrator with -UpdateSource to enable remote updates."
                }, statusCode: StatusCodes.Status409Conflict);

            string source = "";
            string username = "";
            string password = "";
            string sha256 = "";
            if (ctx.Request.ContentLength > 0)
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                if (doc.RootElement.TryGetProperty("source", out var src))
                    source = Clean(src.GetString());
                if (doc.RootElement.TryGetProperty("username", out var user))
                    username = Clean(user.GetString());
                if (doc.RootElement.TryGetProperty("password", out var pw))
                    password = pw.GetString() ?? "";
                if (doc.RootElement.TryGetProperty("sha256", out var hash))
                    sha256 = Clean(hash.GetString()).ToUpperInvariant();
            }

            if (!IsValidUpdateSource(source, username, sha256, out var updateSourceError))
                return Results.BadRequest(new { error = updateSourceError });

            var updaterPath = Path.Combine(AppContext.BaseDirectory, "UpdateAgent.exe");
            if (!File.Exists(updaterPath))
                return Results.Json(new { error = "UpdateAgent.exe is missing from the app folder. Publish the app again with the updater included." }, statusCode: StatusCodes.Status500InternalServerError);

            var tempDir = Path.Combine(Path.GetTempPath(), "DeviceMonUpdateAgent", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var tempUpdaterPath = Path.Combine(tempDir, "UpdateAgent.exe");
            File.Copy(updaterPath, tempUpdaterPath, overwrite: true);

            var monitorPath = Program.CurrentExecutablePath;
            var targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var pid = Environment.ProcessId;
            var requestPath = Path.Combine(tempDir, "update-request.json");
            var statusPath = Path.Combine(targetDir, "update-status.json");
            WriteUpdateStatus(statusPath, new
            {
                status = "starting",
                source,
                startedAt = DateTimeOffset.Now,
                finishedAt = (DateTimeOffset?)null,
                message = "Starting updater silently.",
                logPath = Path.Combine(targetDir, "update.log")
            });

            await File.WriteAllTextAsync(requestPath, JsonSerializer.Serialize(new
            {
                source,
                targetDirectory = targetDir,
                monitorPath,
                monitorPid = pid,
                restart = true,
                username = string.IsNullOrWhiteSpace(username) ? null : username,
                protectedPassword = string.IsNullOrWhiteSpace(password) ? null : SecretProtector.Protect(password),
                sha256 = string.IsNullOrWhiteSpace(sha256) ? null : sha256
            }, JsonOpts));

            try
            {
                var process = Process.Start(new ProcessStartInfo
                {
                    FileName = tempUpdaterPath,
                    Arguments = $"--request \"{requestPath}\"",
                    WorkingDirectory = tempDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (process == null)
                    throw new InvalidOperationException("Windows did not start the updater process.");
            }
            catch (Exception ex)
            {
                WriteUpdateStatus(statusPath, new
                {
                    status = "failed",
                    source,
                    startedAt = DateTimeOffset.Now,
                    finishedAt = DateTimeOffset.Now,
                    message = "Could not start updater: " + ex.Message,
                    logPath = Path.Combine(targetDir, "update.log")
                });
                return Results.Json(new { error = "Could not start updater: " + ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }

            Logger.Instance.Warn($"Dashboard update started from source: {source}");
            Program.ShutdownSoon(1000);
            return Results.Ok(new { status = "update_started" });
        });

        app.MapGet("/api/config/export", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            var settings = await db.GetAllSettingsAsync();
            var backup = new ConfigBackup
            {
                ExportedAt = DateTime.Now,
                AppMappings = await db.GetAppMappingsAsync(),
                Limits = await db.GetLimitRulesAsync(),
                LimitGroups = await db.GetLimitGroupsAsync(),
                Schedules = await db.GetScheduleRulesAsync(),
                Settings = settings
                    .Where(kvp => ExportableSettings.Contains(kvp.Key))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase),
                UserLimits = await db.GetUserLimitRulesAsync(),
                SiteLimits = await db.GetSiteLimitsAsync(),
                UserSiteLimits = await db.GetUserSiteLimitsAsync(),
                HomeworkApps = await db.GetHomeworkAppsAsync(),
                AlwaysAllowedApps = await db.GetAlwaysAllowedAppsAsync(),
                AppCategories = await db.GetAppCategoriesAsync()
            };

            return Results.Json(backup, JsonOpts);
        });

        app.MapPost("/api/config/import", async (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;

            ConfigBackup? backup;
            try
            {
                backup = await JsonSerializer.DeserializeAsync<ConfigBackup>(ctx.Request.Body, JsonOpts);
            }
            catch (JsonException)
            {
                return Results.BadRequest(new { error = "Invalid backup JSON." });
            }

            if (backup == null)
                return Results.BadRequest(new { error = "Backup file is empty." });
            if (backup.Version != 1)
                return Results.BadRequest(new { error = "Unsupported backup version." });

            var validationError = ValidateBackup(backup);
            if (validationError != null)
                return Results.BadRequest(new { error = validationError });
            // Rules for a Windows account that is not on this PC (a backup from another PC) cannot apply here.
            var skippedAccountRules = SkipForeignAccounts(backup);

            await db.ReplaceAppMappingsAsync(backup.AppMappings);
            await db.ReplaceLimitRulesAsync(backup.Limits);
            await db.ReplaceLimitGroupsAsync(backup.LimitGroups);
            await usageTracker.ReloadLimitGroupsAsync();
            await db.ReplaceScheduleRulesAsync(backup.Schedules);
            foreach (var setting in backup.Settings.Where(kvp => ExportableSettings.Contains(kvp.Key)))
            {
                if (setting.Key.Equals("SharedLimitsPerAccount", StringComparison.OrdinalIgnoreCase))
                    await db.SetSharedLimitsPerAccountAsync(bool.Parse(setting.Value));
                else
                    await db.SetSettingAsync(setting.Key, setting.Value);
            }
            if (backup.Settings.TryGetValue("UiLanguage", out var importedLang) && !string.IsNullOrEmpty(importedLang))
                await ScreenTimeClient.PublishLanguageAsync(importedLang);
            if (backup.UserLimits != null) await db.ReplaceUserLimitRulesAsync(backup.UserLimits);
            if (backup.SiteLimits != null) await db.ReplaceSiteLimitsAsync(backup.SiteLimits);
            if (backup.UserSiteLimits != null) await db.ReplaceUserSiteLimitsAsync(backup.UserSiteLimits);
            if (backup.HomeworkApps != null) await db.SetHomeworkAppsAsync(backup.HomeworkApps);
            if (backup.AlwaysAllowedApps != null) await db.SetAlwaysAllowedAppsAsync(backup.AlwaysAllowedApps);
            if (backup.AppCategories != null)
            {
                await db.SetAppCategoriesAsync(backup.AppCategories);
                if (enforcer.Categories is { } categories) await categories.ReloadAsync(db);
            }

            var importedConfig = Program.GetConfig();
            var importedHotKey = await Program.GetDashboardHotKeySettings(importedConfig);
            if (HotKeyService.TryParseHotKey(importedHotKey.Modifiers, importedHotKey.Key, out _, out _, out var normalizedModifiers, out var normalizedKey, out _) &&
                await Program.UpdateDashboardHotKeyAsync(normalizedModifiers, normalizedKey))
            {
                await db.SetSettingAsync("HotKeyModifiers", normalizedModifiers);
                await db.SetSettingAsync("HotKeyKey", normalizedKey);
            }

            enforcer.ClearExceeded();
            scheduler.InvalidateCache();
            tracker.LoadKnownApps(Program.GetConfig().KnownApps);
            foreach (var mapping in await db.GetAppMappingsAsync())
                tracker.AddKnownApp(mapping.ProcessName, mapping.AppName, mapping.CountInBackground, mapping.IgnoreOverlayFocus);
            var importedPauseWhenIdle = await db.GetSettingAsync("PauseTrackingWhenIdle", "false");
            var importedIdleThreshold = await db.GetSettingAsync("IdleThresholdMinutes", "10");
            tracker.ConfigureIdleTracking(
                importedPauseWhenIdle == "true",
                int.TryParse(importedIdleThreshold, out var importedIdleMinutes) ? importedIdleMinutes : 10);
            await emailService.LoadSettingsAsync();
            if (emailService.IsEnabled) emailService.StartPolling(); else emailService.StopPolling();
            await Program.ReloadParentReportingAsync();

            return Results.Ok(new { status = "imported", skippedAccountRules });
        });

        app.MapGet("/api/logs", (HttpContext ctx, int count = 200) =>
        {
            count = Math.Clamp(count, 1, 1000);
            return Results.Json(Logger.Instance.GetRecent(count));
        });

        app.MapDelete("/api/logs", (HttpContext ctx) =>
        {
            Logger.Instance.Clear();
            return Results.Ok(new { status = "cleared" });
        });

        app.MapPost("/api/shutdown", (HttpContext ctx) =>
        {
            var auth = RequireWriteAccess(ctx);
            if (auth != null) return auth;
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                Program.Shutdown();
            });
            return Results.Ok(new { status = "shutting_down" });
        });

        app.MapGet("/api/alerts/stream", async (HttpContext ctx) =>
        {
            ctx.Response.Headers.Append("Content-Type", "text/event-stream");
            ctx.Response.Headers.Append("Cache-Control", "no-cache");
            ctx.Response.Headers.Append("Connection", "keep-alive");
            ctx.Response.Headers.Append("X-Accel-Buffering", "no");

            var ct = ctx.RequestAborted;
            var alerts = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });

            void SendAlert(string type, string appName, int? extra = null)
            {
                if (ct.IsCancellationRequested) return;
                try
                {
                    var data = extra.HasValue
                        ? $"{{\"type\":\"{type}\",\"appName\":\"{EscapeJson(appName)}\",\"value\":{extra}}}"
                        : $"{{\"type\":\"{type}\",\"appName\":\"{EscapeJson(appName)}\"}}";
                    alerts.Writer.TryWrite($"event: {type}\ndata: {data}\n\n");
                }
                catch (Exception ex)
                {
                    Logger.Instance.Error($"SSE queue failed for {type}/{appName}: {ex.Message}");
                }
            }

            Action<string, int, string> breachHandler = (app, delay, proc) => SendAlert("breach", app, delay);
            Action<string, int> countdownHandler = (app, secs) => SendAlert("countdown", app, secs);
            Action<string> killedHandler = app => SendAlert("killed", app);
            Action<string> scheduleKillHandler = app => SendAlert("schedule_kill", app);

            enforcer.OnBreachAlert += breachHandler;
            enforcer.OnCountdownTick += countdownHandler;
            enforcer.OnAppKilled += killedHandler;
            enforcer.OnAppTerminatedBySchedule += scheduleKillHandler;

            try
            {
                await foreach (var alert in alerts.Reader.ReadAllAsync(ct))
                {
                    await ctx.Response.WriteAsync(alert, ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                alerts.Writer.TryComplete();
                enforcer.OnBreachAlert -= breachHandler;
                enforcer.OnCountdownTick -= countdownHandler;
                enforcer.OnAppKilled -= killedHandler;
                enforcer.OnAppTerminatedBySchedule -= scheduleKillHandler;
            }
        });
    }

    private static async Task<string> GetOrCreateAdminTokenAsync(UsageDatabase db)
    {
        var token = CreateAdminToken();
        await PersistAdminTokenHashAsync(db, token);
        return token;
    }

    private static string CreateAdminToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    private static async Task RotateAdminTokenAsync(UsageDatabase db)
    {
        _adminToken = CreateAdminToken();
        await PersistAdminTokenHashAsync(db, _adminToken);
    }

    private static async Task PersistAdminTokenHashAsync(UsageDatabase db, string token)
    {
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        await db.SetSettingAsync("DashboardAdminTokenHash", hash);
        await db.SetSettingAsync("DashboardAdminToken", "");
    }

    private static IResult? CheckLoginRateLimit(HttpContext ctx)
    {
        var key = GetAuthAttemptKey(ctx);
        if (!AuthAttempts.TryGetValue(key, out var state))
            return null;

        if (state.LockedUntil > DateTimeOffset.Now)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling((state.LockedUntil - DateTimeOffset.Now).TotalSeconds));
            ctx.Response.Headers.RetryAfter = seconds.ToString();
            return Results.Json(
                new { error = $"Too many failed login attempts. Try again in {seconds} seconds." },
                statusCode: StatusCodes.Status429TooManyRequests);
        }

        if (state.LockedUntil != default)
            AuthAttempts.TryRemove(key, out _);

        return null;
    }

    private static void RegisterFailedLogin(HttpContext ctx)
    {
        var key = GetAuthAttemptKey(ctx);
        var lockoutTriggered = false;
        AuthAttempts.AddOrUpdate(
            key,
            _ => new AuthAttemptState { FailedCount = 1 },
            (_, state) =>
            {
                state.FailedCount++;
                if (state.FailedCount >= MaxFailedLoginAttempts)
                {
                    lockoutTriggered = state.LockedUntil <= DateTimeOffset.Now;
                    state.LockedUntil = DateTimeOffset.Now.Add(AuthLockoutDuration);
                    Logger.Instance.Warn($"Dashboard login temporarily locked for {key}");
                }
                return state;
            });
        if (lockoutTriggered)
            LoginLockoutDetected?.Invoke(key);
    }

    private static void ResetLoginRateLimit(HttpContext ctx)
    {
        AuthAttempts.TryRemove(GetAuthAttemptKey(ctx), out _);
    }

    private static string GetAuthAttemptKey(HttpContext ctx) =>
        ctx.Connection.RemoteIpAddress?.ToString() ?? "local";

    private static IResult? RequireWriteAccess(HttpContext ctx)
    {
        if (!_adminPasswordSet)
        {
            if (IsLocalSetupAllowed(ctx) && HttpMethods.IsGet(ctx.Request.Method))
                return null;

            return Results.Json(
                new { error = "Set an admin password locally before using dashboard actions." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        var provided = GetProvidedAdminToken(ctx);
        if (IsValidAdminToken(provided))
            return null;

        return Results.Json(new { error = "Admin token required." }, statusCode: StatusCodes.Status401Unauthorized);
    }

    private static bool ShouldGateDashboardAsset(HttpContext ctx)
    {
        if (ctx.Request.Path.StartsWithSegments("/api"))
            return false;

        var path = ctx.Request.Path.Value ?? "";
        if (path.Equals("/login.html", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/quick.html", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("/logo.png", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!_adminPasswordSet)
            return !IsLocalSetupAllowed(ctx);

        return !IsValidAdminToken(GetProvidedAdminToken(ctx));
    }

    private static bool IsLocalSetupAllowed(HttpContext ctx) =>
        IsLocalRequest(ctx) && !HasExternalForwardingHeaders(ctx);

    private static string? GetProvidedAdminToken(HttpContext ctx)
    {
        var provided = ctx.Request.Headers["X-Admin-Token"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(provided))
            provided = ctx.Request.Cookies[AdminCookieName];
        return provided;
    }

    private static bool IsValidAdminToken(string? provided)
    {
        var providedBytes = System.Text.Encoding.UTF8.GetBytes(provided ?? "");
        var expectedBytes = System.Text.Encoding.UTF8.GetBytes(_adminToken);
        return !string.IsNullOrWhiteSpace(_adminToken) &&
            providedBytes.Length == expectedBytes.Length &&
            CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    private static void SetAdminCookie(HttpContext ctx)
    {
        ctx.Response.Cookies.Append(AdminCookieName, _adminToken, new CookieOptions
        {
            HttpOnly = true,
            Secure = IsExternalHttps(ctx),
            SameSite = SameSiteMode.Strict,
            Path = "/"
        });
    }

    private static void ClearAdminCookie(HttpContext ctx)
    {
        ctx.Response.Cookies.Delete(AdminCookieName, new CookieOptions
        {
            Secure = IsExternalHttps(ctx),
            SameSite = SameSiteMode.Strict,
            Path = "/"
        });
    }

    private static bool IsExternalHttps(HttpContext ctx) =>
        ctx.Request.IsHttps ||
        string.Equals(ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault(), "https", StringComparison.OrdinalIgnoreCase) ||
        (ctx.Request.Headers["Cf-Visitor"].FirstOrDefault()?.Contains("\"scheme\":\"https\"", StringComparison.OrdinalIgnoreCase) ?? false);

    private static bool HasExternalForwardingHeaders(HttpContext ctx) =>
        ctx.Request.Headers.ContainsKey("CF-Connecting-IP") ||
        ctx.Request.Headers.ContainsKey("CF-Ray") ||
        ctx.Request.Headers.ContainsKey("X-Forwarded-For") ||
        ctx.Request.Headers.ContainsKey("X-Real-IP") ||
        ctx.Request.Headers.ContainsKey("Forwarded");

    private static bool IsLocalRequest(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        return ip == null || System.Net.IPAddress.IsLoopback(ip);
    }

    private static string Clean(string? value) => InputValidation.Clean(value);

    private static bool IsValidAppName(string value) => InputValidation.IsValidAppName(value);
    /// <summary>Whether the app has a limit that applies to everyone or, with an account, to that account.</summary>
    private static async Task<bool> HasLimitForAsync(UsageDatabase db, string appName, string userSid) =>
        (await db.GetLimitRulesAsync()).Any(l => l.AppName.Equals(appName, StringComparison.OrdinalIgnoreCase))
        || userSid.Length > 0 && (await db.GetUserLimitRulesAsync(userSid)).Any(l => l.AppName.Equals(appName, StringComparison.OrdinalIgnoreCase));

    private static bool IsValidProcessName(string value) => InputValidation.IsValidProcessName(value);

    // Shared by the homework and always-allowed app lists and the category choices (small settings rewritten whole).
    private static readonly SemaphoreSlim _homeworkAppsGate = new(1, 1);

    private static async Task<IResult> SendProgramsAsync(ScreenTimeRequest request, HttpContext ctx)
    {
        try
        {
            var reply = await ScreenTimeClient.SendAsync(request, ctx.RequestAborted);
            return reply.Ok ? Results.Ok() : Results.BadRequest(new { error = reply.Error });
        }
        catch { return Results.Json(new { error = "The screen-time service is unavailable." }, statusCode: StatusCodes.Status503ServiceUnavailable); }
    }

    private static bool IsHttpUrl(string value) => InputValidation.IsValidHttpUrl(value);

    // The service's last check-in result, from its status file.
    private static object? ReadHeartbeatStatus()
    {
        try
        {
            if (!File.Exists(ScreenTimeFiles.StatusPath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(ScreenTimeFiles.StatusPath));
            return doc.RootElement.TryGetProperty("heartbeat", out var h) ? JsonSerializer.Deserialize<object>(h.GetRawText()) : null;
        }
        catch { return null; }
    }

    private static async Task<JsonDocument?> TryParseBodyAsync(HttpContext ctx)
    {
        try { return await JsonDocument.ParseAsync(ctx.Request.Body); }
        catch (JsonException) { return null; }
    }

    public sealed class OtherPc
    {
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
    }

    private static bool IsValidUpdateSource(string source, string username, string sha256, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(source) || source.Length > 2048 || source.Any(char.IsControl))
        {
            error = "Update source is required.";
            return false;
        }

        if (Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                error = "Remote update URLs must use HTTPS.";
                return false;
            }
            if (sha256.Length != 64 || sha256.Any(c => !Uri.IsHexDigit(c)))
            {
                error = "HTTPS updates require a valid 64-character SHA-256.";
                return false;
            }
            return true;
        }

        if (source.StartsWith(@"\\", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(username))
            return true;

        try
        {
            var fullPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(source));
            if (!Directory.Exists(fullPath))
            {
                error = "Update source folder does not exist on the child PC.";
                return false;
            }

            return true;
        }
        catch
        {
            error = "Update source must be a folder path, UNC path, or http/https ZIP URL.";
            return false;
        }
    }

    private static bool IsValidEmail(string value) =>
        MimeKit.MailboxAddress.TryParse(value, out _);

    private static bool IsValidEmailList(string value)
    {
        var emails = value.Split(new[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return emails.Length > 0 && emails.All(IsValidEmail);
    }

    private static readonly HashSet<string> ExportableSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "KillDelaySeconds",
        "ShowWarning",
        "WarningMessage",
        "WebhookUrl",
        "EmailAddress",
        "EmailAllowedSender",
        "EmailNotifyEnabled",
        "EmailBreachNotifyEnabled",
        "EmailKillNotifyEnabled",
        "EmailStartNotifyEnabled",
        "EmailControlEnabled",
        "EmailDeviceId",
        "UiLanguage",
        "PauseTrackingWhenIdle",
        "IdleThresholdMinutes",
        "SummaryEnabled",
        "SummaryFrequency",
        "SummaryTime",
        "SummaryWeeklyDay",
        "SummaryMonthlyDay",
        "TamperAlertsEnabled",
        "TrackWebsites",
        "ShowTimeLeft",
        "NewAppAlertsEnabled",
        "SiteAllowOnly",
        "SafeBrowsing",
        "SharedLimitsPerAccount",
        "HotKeyModifiers",
        "HotKeyKey"
    };

    private static readonly HashSet<string> AllowedLanguages = new(StringComparer.OrdinalIgnoreCase)
    {
        "en", "de", "es", "ru", "fr"
    };

    /// <summary>Drops rules for Windows accounts that do not exist on this PC; returns how many.</summary>
    private static int SkipForeignAccounts(ConfigBackup backup)
    {
        var known = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        bool Foreign(string? sid)
        {
            if (string.IsNullOrEmpty(sid)) return false;
            if (!known.TryGetValue(sid, out var exists))
            {
                try { new System.Security.Principal.SecurityIdentifier(sid).Translate(typeof(System.Security.Principal.NTAccount)); exists = true; }
                catch { exists = false; }
                known[sid] = exists;
            }
            return !exists;
        }
        var skipped = backup.LimitGroups.RemoveAll(g => Foreign(g.UserSid)) + backup.Schedules.RemoveAll(s => Foreign(s.UserSid));
        if (backup.UserLimits != null) skipped += backup.UserLimits.RemoveAll(l => Foreign(l.UserSid));
        if (backup.UserSiteLimits != null) skipped += backup.UserSiteLimits.RemoveAll(l => Foreign(l.UserSid));
        return skipped;
    }

    private static string? ValidateBackup(ConfigBackup backup)
    {
        if (backup.AppMappings.Count > 500 || backup.Limits.Count > 500 || backup.Schedules.Count > 500 || backup.LimitGroups.Count > 100)
            return "Backup contains too many records.";

        var cleanMappings = new List<AppMapping>();
        foreach (var mapping in backup.AppMappings)
        {
            var processName = Clean(mapping.ProcessName);
            var appName = Clean(mapping.AppName);
            if (!IsValidProcessName(processName) || !IsValidAppName(appName))
                return "Backup contains an invalid app mapping.";
            cleanMappings.Add(new AppMapping(
                processName,
                appName,
                mapping.CountInBackground,
                mapping.IgnoreOverlayFocus));
        }
        backup.AppMappings = cleanMappings;

        foreach (var limit in backup.Limits)
        {
            limit.AppName = Clean(limit.AppName);
            if (!IsValidAppName(limit.AppName) || limit.DailyMaxMinutes is < 1 or > 1440)
                return "Backup contains an invalid app limit.";
        }

        var groupedApps = new List<(string Sid, string App)>();
        var groupedCategories = new List<(string Sid, string Category)>();
        foreach (var group in backup.LimitGroups)
        {
            group.Id = 0;
            group.Name = Clean(group.Name);
            group.AppNames = (group.AppNames ?? new()).Select(Clean).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            group.Category ??= "";
            if (group.Category.Length > 0 && !AppCategories.Names.Contains(group.Category))
                return "Backup contains an invalid limit group.";
            if (group.Category.Length > 0 && groupedCategories.Any(g => g.Category == group.Category
                    && (g.Sid.Length == 0 || (group.UserSid ?? "").Length == 0 || g.Sid == group.UserSid)))
                return "Two limit groups for the same account cover the same category in the backup.";
            if (group.Category.Length > 0) groupedCategories.Add((group.UserSid ?? "", group.Category));
            if (!IsValidAppName(group.Name) || group.DailyMaxMinutes is < 1 or > 1440 || (group.AppNames.Count == 0 && group.Category.Length == 0) ||
                group.AppNames.Count > 100 || group.AppNames.Any(name => !IsValidAppName(name)))
                return "Backup contains an invalid limit group.";
            group.UserSid ??= "";
            if (group.UserSid.Length > 0 && !AccountIdentity.IsValidSid(group.UserSid))
                return "Backup contains an invalid limit group.";
            // Same rule as the dashboard: an app may not be in two groups that apply to the same account.
            if (group.AppNames.Any(name => groupedApps.Any(g => g.App.Equals(name, StringComparison.OrdinalIgnoreCase)
                    && (g.Sid.Length == 0 || group.UserSid.Length == 0 || g.Sid == group.UserSid))))
                return "An app belongs to more than one limit group for the same account in the backup.";
            groupedApps.AddRange(group.AppNames.Select(name => (group.UserSid, name)));
        }

        foreach (var rule in backup.Schedules)
        {
            if (!NormalizeScheduleRule(rule))
                return "Backup contains an invalid schedule rule.";
        }

        if (backup.UserLimits is { } userLimits)
        {
            if (userLimits.Count > 300) return "Backup contains too many records.";
            foreach (var limit in userLimits)
            {
                if (limit == null) return "Backup contains an invalid account limit.";
                limit.AppName = Clean(limit.AppName);
                if (!IsValidAppName(limit.AppName) || limit.DailyMaxMinutes is < 1 or > 1440 || !AccountIdentity.IsValidSid(limit.UserSid))
                    return "Backup contains an invalid account limit.";
            }
            backup.UserLimits = userLimits.GroupBy(l => (l.AppName.ToLowerInvariant(), l.UserSid)).Select(g => g.Last()).ToList();
        }

        foreach (var (sites, forAccount) in new[] { (backup.SiteLimits, false), (backup.UserSiteLimits, true) })
        {
            if (sites == null) continue;
            if (sites.Count > MonitorAndControl.ScreenTime.SiteBlocking.MaxHosts * (forAccount ? 10 : 1)) return "Backup contains too many website rules.";
            foreach (var site in sites)
            {
                if (site == null || !MonitorAndControl.ScreenTime.SiteBlocking.TryNormalizeHost(site.Host, out var host) || site.DailyMaxMinutes is < -1 or > 1440)
                    return "Backup contains an invalid website rule.";
                site.Host = host;
                site.UserSid ??= "";
                if (forAccount ? !AccountIdentity.IsValidSid(site.UserSid) : site.UserSid.Length > 0)
                    return "Backup contains an invalid website rule.";
            }
        }

        foreach (var list in new[] { backup.HomeworkApps, backup.AlwaysAllowedApps })
        {
            if (list == null) continue;
            if (list.Count > 500) return "Backup contains too many records.";
            for (var i = 0; i < list.Count; i++)
            {
                list[i] = Clean(list[i]);
                if (!IsValidAppName(list[i])) return "Backup contains an invalid app name.";
            }
        }

        if (backup.AppCategories is { } chosenCategories)
        {
            if (chosenCategories.Count > AppCategories.MaxOverrides) return "Backup contains too many records.";
            var clean = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (app, category) in chosenCategories)
            {
                var name = Clean(app);
                if (!IsValidAppName(name) || !AppCategories.IsValid(category)) return "Backup contains an invalid app category.";
                clean[name] = category;
            }
            backup.AppCategories = clean;
        }

        var cleanSettings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in backup.Settings)
        {
            if (!ExportableSettings.Contains(key))
                continue;

            var cleanValue = Clean(value);
            switch (key)
            {
                case "KillDelaySeconds":
                    if (!int.TryParse(cleanValue, out var delay) || delay is < 5 or > 300)
                        return "Backup contains an invalid kill delay.";
                    break;
                case "ShowWarning":
                case "PauseTrackingWhenIdle":
                case "SummaryEnabled":
                case "TamperAlertsEnabled":
                case "TrackWebsites":
                case "ShowTimeLeft":
                case "NewAppAlertsEnabled":
                case "SiteAllowOnly":
                case "SafeBrowsing":
                case "SharedLimitsPerAccount":
                case "EmailNotifyEnabled":
                case "EmailBreachNotifyEnabled":
                case "EmailKillNotifyEnabled":
                case "EmailStartNotifyEnabled":
                case "EmailControlEnabled":
                    if (!bool.TryParse(cleanValue, out _))
                        return $"Backup contains an invalid boolean setting: {key}.";
                    break;
                case "IdleThresholdMinutes":
                    if (!int.TryParse(cleanValue, out var idleMinutes) || idleMinutes is < 1 or > 240)
                        return "Backup contains an invalid idle threshold.";
                    break;
                case "SummaryFrequency":
                    if (cleanValue is not ("daily" or "weekly" or "monthly"))
                        return "Backup contains an invalid summary frequency.";
                    break;
                case "SummaryTime":
                    if (!TimeSpan.TryParse(cleanValue, out var summaryTime) || summaryTime < TimeSpan.Zero || summaryTime >= TimeSpan.FromDays(1))
                        return "Backup contains an invalid summary time.";
                    break;
                case "SummaryWeeklyDay":
                    if (!int.TryParse(cleanValue, out var weeklyDay) || weeklyDay is < 0 or > 6)
                        return "Backup contains an invalid weekly summary day.";
                    break;
                case "SummaryMonthlyDay":
                    if (!int.TryParse(cleanValue, out var monthlyDay) || monthlyDay is < 1 or > 31)
                        return "Backup contains an invalid monthly summary day.";
                    break;
                case "EmailDeviceId":
                    var normalizedDeviceId = EmailService.NormalizeDeviceId(cleanValue);
                    if (normalizedDeviceId.Length is < 1 or > 40)
                        return "Backup contains an invalid email device ID.";
                    cleanValue = normalizedDeviceId;
                    break;
                case "UiLanguage":
                    if (!AllowedLanguages.Contains(cleanValue))
                        return "Backup contains an unsupported language.";
                    break;
                case "HotKeyModifiers":
                    if (!HotKeyService.TryParseHotKey(cleanValue, backup.Settings.GetValueOrDefault("HotKeyKey", "H"), out _, out _, out _, out _, out _))
                        return "Backup contains an invalid hotkey modifier.";
                    break;
                case "HotKeyKey":
                    if (!HotKeyService.TryParseHotKey(backup.Settings.GetValueOrDefault("HotKeyModifiers", "Control+Alt"), cleanValue, out _, out _, out _, out _, out _))
                        return "Backup contains an invalid hotkey key.";
                    break;
                case "WebhookUrl":
                    if (!string.IsNullOrEmpty(cleanValue) && !IsHttpUrl(cleanValue))
                        return "Backup contains an invalid webhook URL.";
                    break;
                case "WarningMessage":
                    if (cleanValue.Length > 200)
                        return "Backup contains a warning message that is too long.";
                    break;
                case "EmailAddress":
                    if (!string.IsNullOrEmpty(cleanValue) && !IsValidEmail(cleanValue))
                        return "Backup contains an invalid email address.";
                    break;
                case "EmailAllowedSender":
                    if (!string.IsNullOrEmpty(cleanValue) && !IsValidEmailList(cleanValue))
                        return "Backup contains an invalid allowed sender list.";
                    break;
            }

            cleanSettings[key] = cleanValue;
        }

        backup.Settings = cleanSettings;
        return null;
    }

    private static bool NormalizeScheduleRule(ScheduleRule rule)
    {
        rule.AppName = Clean(rule.AppName);
        rule.DayOfWeek = Clean(rule.DayOfWeek);
        rule.StartTime = Clean(rule.StartTime);
        rule.EndTime = Clean(rule.EndTime);

        if (!string.IsNullOrEmpty(rule.AppName) && !IsValidAppName(rule.AppName))
            return false;
        rule.UserSid ??= "";
        if (rule.UserSid.Length > 0 && !AccountIdentity.IsValidSid(rule.UserSid))
            return false;
        if (!AllowedDays.Contains(rule.DayOfWeek))
            return false;
        if (!TimeSpan.TryParse(rule.StartTime, out _) ||
            !TimeSpan.TryParse(rule.EndTime, out _))
            return false;

        return true;
    }

    private static readonly HashSet<string> AllowedDays = new(StringComparer.OrdinalIgnoreCase)
    {
        "Weekday", "Weekend", "Everyday",
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday"
    };

    private static string EscapeJson(string s)
    {
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"")
            .Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
    }

    // "system" when the SYSTEM watchdog has a trusted update source configured
    // (protected install); "local" otherwise. Published by GameHost; read-only here.
    private static string GetUpdateChannelMode()
    {
        try
        {
            var path = Path.Combine(AppPaths.DataDir, "update-channel.json");
            if (!File.Exists(path))
                return "local";
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return doc.RootElement.TryGetProperty("mode", out var m) ? (m.GetString() ?? "local") : "local";
        }
        catch
        {
            return "local";
        }
    }

    private static void WriteUpdateStatus(string path, object status)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(status, JsonOpts));
        }
        catch (Exception ex)
        {
            Logger.Instance.Error($"Failed to write update status: {ex.Message}");
        }
    }

    private static string[] ReadLogTail(string path, int count)
    {
        try
        {
            if (!File.Exists(path))
                return [];

            return File.ReadLines(path)
                .TakeLast(Math.Max(1, count))
                .ToArray();
        }
        catch (Exception ex)
        {
            return [$"Could not read update log: {ex.Message}"];
        }
    }

    public static async Task StopAsync()
    {
        if (_app != null)
            await _app.StopAsync();
    }

    private sealed class AuthAttemptState
    {
        public int FailedCount { get; set; }
        public DateTimeOffset LockedUntil { get; set; }
    }
}
