using System.Globalization;
using System.IO.Compression;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Serilog;
using TrackWashingMachine.Data;
using TrackWashingMachine.Models;
using TrackWashingMachine.Services;

Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(new ConfigurationBuilder()
        .AddJsonFile("appsettings.json")
        .Build())
    .CreateBootstrapLogger();

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService();

builder.Host.UseSerilog((ctx, services, cfg) =>
    cfg.ReadFrom.Configuration(ctx.Configuration)
       .ReadFrom.Services(services));

// ── Services ───────────────────────────────────────────────────────────────
builder.Services.AddRazorPages();

builder.Services.AddSingleton<SqliteDb>();
builder.Services.AddSingleton<MachineEventLog>();
builder.Services.AddScoped<UserRepository>();
builder.Services.AddScoped<ConsumptionRepository>();
builder.Services.AddScoped<PaymentRepository>();
builder.Services.AddScoped<MachineStateRepository>();
builder.Services.AddScoped<SettingsRepository>();
builder.Services.AddScoped<TariffRepository>();
builder.Services.AddScoped<BillingRateRepository>();
builder.Services.AddScoped<AnnouncementRepository>();
builder.Services.AddScoped<CycleEndLogRepository>();
// End-of-cycle log (30 days in the DB). Registered before the monitors so it is listening
// before either of them can end a cycle.
builder.Services.AddSingleton<CycleEndLogger>();
builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<CycleEndLogger>());

// Keyed Tapo services — each creates its own HttpClient+CookieContainer
builder.Services.AddKeyedSingleton<ITapoService>("washer", (sp, _) =>
    new TapoService(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILogger<TapoService>>(),
        "Tapo:Washer"));

builder.Services.AddKeyedSingleton<ITapoService>("dryer", (sp, _) =>
    new TapoService(
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILogger<TapoService>>(),
        "Tapo:Dryer"));

// Keyed machine monitors — each reads its own threshold config section
builder.Services.AddKeyedSingleton<MachineMonitorService>("washer", (sp, _) =>
    new MachineMonitorService(
        "Washer",
        "Tapo:Washer",
        sp.GetRequiredKeyedService<ITapoService>("washer"),
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILogger<MachineMonitorService>>(),
        sp.GetRequiredService<MachineEventLog>()));

builder.Services.AddKeyedSingleton<MachineMonitorService>("dryer", (sp, _) =>
    new MachineMonitorService(
        "Dryer",
        "Tapo:Dryer",
        sp.GetRequiredKeyedService<ITapoService>("dryer"),
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<IConfiguration>(),
        sp.GetRequiredService<ILogger<MachineMonitorService>>(),
        sp.GetRequiredService<MachineEventLog>()));

// Host both monitors as background services.
// AddHostedService uses TryAddEnumerable which deduplicates by implementation type —
// calling it twice with MachineMonitorService silently drops the second registration.
// AddSingleton<IHostedService> bypasses that check and registers both independently.
builder.Services.AddSingleton<IHostedService>(sp =>
    sp.GetRequiredKeyedService<MachineMonitorService>("washer"));
builder.Services.AddSingleton<IHostedService>(sp =>
    sp.GetRequiredKeyedService<MachineMonitorService>("dryer"));

// ── Telegram ───────────────────────────────────────────────────────────────
// Both hosted services no-op when the section is absent or Enabled=false, so the
// app runs unchanged without a bot token.
builder.Services.Configure<TelegramOptions>(
    builder.Configuration.GetSection(TelegramOptions.SectionName));
builder.Services.AddScoped<CycleReportRepository>();
builder.Services.AddSingleton<PiHealthService>();
builder.Services.AddSingleton<PowerLogReader>();
builder.Services.AddSingleton<CycleReportService>();
// Singleton HttpClient with a bounded connection lifetime: the bot long-polls for the
// life of the process, and without this the connection (and its DNS result) never refreshes.
builder.Services.AddSingleton<TelegramClient>(sp => new TelegramClient(
    new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) }),
    sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<TelegramOptions>>(),
    sp.GetRequiredService<ILogger<TelegramClient>>()));
builder.Services.AddSingleton<TelegramNotifier>();
builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<TelegramNotifier>());
builder.Services.AddHostedService<TelegramBotService>();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath        = "/Login";
        o.LogoutPath       = "/Logout";
        o.AccessDeniedPath = "/Login";
        o.ExpireTimeSpan   = TimeSpan.FromDays(7);
        o.SlidingExpiration = true;
    });

builder.Services.AddAuthorization(o =>
    o.AddPolicy("AdminOnly", p => p.RequireRole("Admin")));

var app = builder.Build();

// ── Init DB ────────────────────────────────────────────────────────────────
var startupLog = app.Services.GetRequiredService<ILogger<Program>>();
var ver = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?";
startupLog.LogInformation("TrackWashingMachine v{Version} starting", ver);

using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<SqliteDb>().InitializeAsync();
    // Mirror the hourly rates for messages and logs; SQL reads the table itself.
    await scope.ServiceProvider.GetRequiredService<BillingRateRepository>().RefreshCacheAsync();
}

// ── Middleware ─────────────────────────────────────────────────────────────
if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error");

// Static files carry no Cache-Control by default, which leaves browsers to guess a
// freshness lifetime of 10% of the file's age. A deploy rewrites these files, so right
// after one their lifetime is minutes and every page switch revalidates all of them.
// Requests from asp-append-version carry ?v=<content hash>, so a changed file gets a new
// URL and its old URL can be cached forever; the rest (the Inter woff2 files) never
// change content under a given name, so a week is safe.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl =
        ctx.Context.Request.Query.ContainsKey("v")
            ? "public,max-age=31536000,immutable"
            : "public,max-age=604800"
});
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

// ── Auth ───────────────────────────────────────────────────────────────────

app.MapPost("/api/auth/login", async (HttpContext ctx, UserRepository users, LoginRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
        return Results.BadRequest(new { error = "Username and password required" });

    var user = await users.GetByUsernameAsync(req.Username);
    if (user == null || !BCrypt.Net.BCrypt.Verify(req.Password, user.PasswordHash))
        return Results.Unauthorized();

    var claims = new List<Claim>
    {
        new(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new(ClaimTypes.Name, user.Username),
        new("Apartment", user.Apartment)
    };
    if (user.IsAdmin)
        claims.Add(new Claim(ClaimTypes.Role, "Admin"));

    var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
    await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));

    return Results.Ok(new { user.Id, user.Username, user.IsAdmin });
});

app.MapPost("/api/auth/logout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Ok();
}).RequireAuthorization();

// ── Machine Status (both machines in one call) ─────────────────────────────

app.MapGet("/api/machines/status", (
    [FromKeyedServices("washer")] MachineMonitorService washer,
    [FromKeyedServices("dryer")]  MachineMonitorService dryer) =>
{
    return Results.Ok(new
    {
        washer = MachineStatus(washer),
        dryer  = MachineStatus(dryer)
    });
}).RequireAuthorization();

static object MachineStatus(MachineMonitorService m) => new
{
    cycleRunning     = m.CycleRunning,
    currentUser      = m.CurrentUsername,
    currentUserId    = m.CurrentUserId,
    powerWatts       = m.CurrentPowerW,
    plugOn           = m.PlugOn,
    startedAt        = m.ClaimedAt,
    isIdle           = m.IsIdle,
    startThresholdW  = m.StartThresholdW,
    estimatedEnd     = m.EstimatedEndUtc,
    phase            = m.Phase,
    claimExpiresAt   = m.ClaimExpiresAt
};

// ── Admin: end-of-cycle log (last 30 days) ────────────────────────────────
app.MapGet("/api/admin/cycle-end-log", async (string? machine, int? limit, CycleEndLogRepository repo) =>
    Results.Ok(await repo.GetRecentAsync(
        machine is "Washer" or "Dryer" ? machine : null, limit ?? 200))
).RequireAuthorization("AdminOnly");

// ── Machine Control ────────────────────────────────────────────────────────

app.MapPost("/api/machine/{key}/start", async (
    string key,
    HttpContext ctx,
    [FromKeyedServices("washer")] MachineMonitorService washer,
    [FromKeyedServices("dryer")]  MachineMonitorService dryer) =>
{
    var monitor  = key == "dryer" ? dryer : washer;
    var userId   = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var username = ctx.User.FindFirstValue(ClaimTypes.Name)!;

    if (monitor.CycleRunning)
        return Results.Conflict(new
        {
            error = $"{monitor.MachineName} is busy — currently used by {monitor.CurrentUsername}"
        });

    await monitor.StartCycleAsync(userId, username);
    return Results.Ok(new { message = $"{monitor.MachineName} started", username });
}).RequireAuthorization();

app.MapPost("/api/machine/{key}/stop", async (
    string key,
    HttpContext ctx,
    [FromKeyedServices("washer")] MachineMonitorService washer,
    [FromKeyedServices("dryer")]  MachineMonitorService dryer) =>
{
    var monitor = key == "dryer" ? dryer : washer;

    // Only admins may stop a machine
    if (!ctx.User.IsInRole("Admin"))
        return Results.Forbid();

    await monitor.StopCycleAsync();
    return Results.Ok(new { message = $"{monitor.MachineName} stopped" });
}).RequireAuthorization();

// ── Admin: Direct Plug Control ────────────────────────────────────────────

app.MapPost("/api/admin/machine/{key}/plug/{action}", async (
    string key, string action,
    [FromKeyedServices("washer")] ITapoService washerTapo,
    [FromKeyedServices("dryer")]  ITapoService dryerTapo) =>
{
    var tapo = key == "dryer" ? dryerTapo : washerTapo;
    if (action == "on")
        await tapo.TurnOnAsync();
    else if (action == "off")
        await tapo.TurnOffAsync();
    else
        return Results.BadRequest(new { error = "action must be 'on' or 'off'" });

    return Results.Ok(new { key, action });
}).RequireAuthorization("AdminOnly");

// ── Admin: Add manual cycle record ────────────────────────────────────────
app.MapPost("/api/admin/cycles/manual", async (ConsumptionRepository repo, ManualCycleRequest req) =>
{
    if (req.UserId <= 0) return Results.BadRequest(new { error = "Invalid user" });
    if (req.EndTime <= req.StartTime) return Results.BadRequest(new { error = "End time must be after start time" });
    var machine = req.Machine == "Dryer" ? "Dryer" : "Washer";
    await repo.AddManualRecordAsync(req.UserId, machine, req.StartTime, req.EndTime);
    return Results.Ok(new { message = "Cycle added" });
}).RequireAuthorization("AdminOnly");

// ── Admin: Assign running machine to a user ───────────────────────────────
app.MapPost("/api/admin/machine/{key}/assign/{userId:int}", async (
    string key, int userId,
    [FromKeyedServices("washer")] MachineMonitorService washer,
    [FromKeyedServices("dryer")]  MachineMonitorService dryer,
    UserRepository users) =>
{
    var monitor = key == "dryer" ? dryer : washer;
    if (monitor.CycleRunning)
        return Results.Conflict(new { error = "A cycle is already running for this machine" });

    var user = await users.GetByIdAsync(userId);
    if (user == null) return Results.NotFound(new { error = "User not found" });

    await monitor.StartCycleAsync(user.Id, user.Username);
    return Results.Ok(new { message = $"{monitor.MachineName} assigned to {user.Username}" });
}).RequireAuthorization("AdminOnly");

// ── Admin: User Management ─────────────────────────────────────────────────

app.MapGet("/api/admin/users", async (UserRepository users) =>
    Results.Ok(await users.GetAllAsync())
).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/users", async (UserRepository users, CreateUserRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
        return Results.BadRequest(new { error = "Username and password required" });

    if (await users.GetByUsernameAsync(req.Username) != null)
        return Results.Conflict(new { error = "Username already exists" });

    var id = await users.CreateAsync(req.Username, BCrypt.Net.BCrypt.HashPassword(req.Password),
        req.Apartment ?? "", req.IsAdmin);
    return Results.Ok(new { id });
}).RequireAuthorization("AdminOnly");

app.MapPut("/api/admin/users/{id:int}", async (int id, UserRepository users, UpdateUserRequest req) =>
{
    var user = await users.GetByIdAsync(id);
    if (user == null) return Results.NotFound();

    await users.UpdateAsync(id, req.Username ?? user.Username, req.Apartment ?? user.Apartment, req.IsAdmin);
    if (!string.IsNullOrWhiteSpace(req.NewPassword))
        await users.UpdatePasswordAsync(id, BCrypt.Net.BCrypt.HashPassword(req.NewPassword));

    return Results.Ok();
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/users/{id:int}/archive", async (int id, HttpContext ctx, UserRepository users) =>
{
    var selfId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    if (id == selfId) return Results.BadRequest(new { error = "Cannot archive your own account" });
    var user = await users.GetByIdAsync(id);
    if (user == null) return Results.NotFound();
    await users.SetArchivedAsync(id, true);
    return Results.Ok();
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/users/{id:int}/unarchive", async (int id, UserRepository users) =>
{
    var user = await users.GetByIdAsync(id);
    if (user == null) return Results.NotFound();
    await users.SetArchivedAsync(id, false);
    return Results.Ok();
}).RequireAuthorization("AdminOnly");

app.MapDelete("/api/admin/users/{id:int}", async (int id, HttpContext ctx, UserRepository users) =>
{
    var selfId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    if (id == selfId) return Results.BadRequest(new { error = "Cannot delete your own account" });
    await users.DeleteAsync(id);
    return Results.Ok();
}).RequireAuthorization("AdminOnly");

// ── Admin: Billing ─────────────────────────────────────────────────────────

// A tenant's account is every cycle charge minus every payment and correction. Each
// payment or correction is its own entry; nothing is stored per month, so every screen
// below derives the same balance.

// Literal routes (/balances, /outstanding, /apt-summary) win over {month} in routing.
app.MapGet("/api/admin/billing/{month}", async (string month, PaymentRepository payments) =>
    System.Text.RegularExpressions.Regex.IsMatch(month, @"^\d{4}-(0[1-9]|1[0-2])$")
        ? Results.Ok(await payments.GetMonthlyBillsAsync(month))
        : Results.BadRequest(new { error = "Month must be yyyy-MM" })
).RequireAuthorization("AdminOnly");

// Every tenant's account position, moved-out tenants included.
app.MapGet("/api/admin/billing/balances", async (PaymentRepository payments) =>
    Results.Ok(await payments.GetAccountsAsync())
).RequireAuthorization("AdminOnly");

// Tenants with charges from before this month still unpaid.
app.MapGet("/api/admin/billing/outstanding", async (PaymentRepository payments) =>
    Results.Ok((await payments.GetAccountsAsync()).Where(a => a.Overdue > 0.001))
).RequireAuthorization("AdminOnly");

// Per-apartment rollup of the same accounts. Balance positive = owed, as everywhere else.
app.MapGet("/api/admin/billing/apt-summary", async (PaymentRepository payments) =>
{
    var rows = (await payments.GetAccountsAsync())
        .GroupBy(a => string.IsNullOrWhiteSpace(a.Apartment) ? "—" : a.Apartment)
        .OrderBy(g => g.Key)
        .Select(g => new
        {
            apartment    = g.Key,
            totalCharged = Math.Round(g.Sum(a => a.TotalCharged), 2),
            totalPaid    = Math.Round(g.Sum(a => a.TotalPaid), 2),
            balance      = Math.Round(g.Sum(a => a.Balance), 2)
        });
    return Results.Ok(rows);
}).RequireAuthorization("AdminOnly");

// One tenant's account: balance summary plus the full bank-style statement.
app.MapGet("/api/admin/users/{id:int}/account", async (int id, PaymentRepository payments) =>
    await payments.GetAccountViewAsync(id) is { } view ? Results.Ok(view) : Results.NotFound()
).RequireAuthorization("AdminOnly");

// The signed-in tenant's own account — scoped by their claim, never by a route
// parameter, so nobody can read someone else's statement.
app.MapGet("/api/my/account", async (HttpContext ctx, PaymentRepository payments) =>
{
    var userId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    return await payments.GetAccountViewAsync(userId) is { } view ? Results.Ok(view) : Results.NotFound();
}).RequireAuthorization();

// Record a payment (money received) or a correction (balance change with a reason).
app.MapPost("/api/admin/users/{id:int}/entries", async (
    int id, EntryRequest req, PaymentRepository payments, UserRepository users, ILogger<Program> log) =>
{
    var user = await users.GetByIdAsync(id);
    if (user is null || user.IsAdmin) return Results.NotFound(new { error = "Tenant not found" });

    var kind   = (req.Kind ?? EntryKinds.Payment).Trim().ToLowerInvariant();
    var notes  = (req.Notes ?? "").Trim();
    var amount = Math.Round(req.Amount, 2);

    if (notes.Length > 200)
        return Results.BadRequest(new { error = "Note is too long (max 200 characters)" });
    if (!double.IsFinite(amount) || Math.Abs(amount) > 1000)
        return Results.BadRequest(new { error = "Amount must be between -1000 and 1000" });

    switch (kind)
    {
        case EntryKinds.Payment:
            if (amount <= 0)
                return Results.BadRequest(new { error = "A payment must be more than €0. To take money off an account, delete the wrong entry or add a correction." });
            break;
        case EntryKinds.Correction:
            if (amount == 0)
                return Results.BadRequest(new { error = "A correction cannot be €0" });
            if (notes.Length == 0)
                return Results.BadRequest(new { error = "A correction needs a reason — it is shown to the tenant" });
            break;
        default:
            return Results.BadRequest(new { error = "Kind must be 'payment' or 'correction'" });
    }

    // When the money changed hands. Defaults to now; a past date is allowed (cash handed
    // over last week), a future one is not. One day of slack covers the admin being ahead
    // of UTC.
    var paidAt = DateTime.UtcNow;
    if (!string.IsNullOrWhiteSpace(req.Date))
    {
        if (!DateOnly.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return Results.BadRequest(new { error = "Date must be yyyy-MM-dd" });
        var today = DateOnly.FromDateTime(paidAt);
        if (d > today.AddDays(1))
            return Results.BadRequest(new { error = "Date cannot be in the future" });
        if (d < today)
            paidAt = d.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc);
    }

    var entryId = await payments.AddEntryAsync(id, kind, amount, paidAt, notes);
    log.LogInformation("Admin recorded {Kind} #{EntryId} for user {UserId}: EUR {Amount:0.00} ({Notes})",
                       kind, entryId, id, amount, notes);
    var account = await payments.GetAccountAsync(id);
    return Results.Ok(new { entryId, balance = account?.Balance ?? 0 });
}).RequireAuthorization("AdminOnly");

// Remove one payment or correction entered by mistake. Every screen recalculates from the
// remaining entries, and what was removed is logged.
app.MapDelete("/api/admin/entries/{id:int}", async (int id, PaymentRepository payments, ILogger<Program> log) =>
{
    var removed = await payments.DeleteEntryAsync(id);
    if (removed is null) return Results.NotFound(new { error = "Entry not found" });

    log.LogWarning("Admin deleted {Kind} #{EntryId} for user {UserId}: EUR {Amount:0.00} dated {PaidAt:o} ({Notes})",
                   removed.Kind, removed.Id, removed.UserId, removed.Amount, removed.PaidAt, removed.Notes);
    var account = await payments.GetAccountAsync(removed.UserId);
    return Results.Ok(new { removed, balance = account?.Balance ?? 0 });
}).RequireAuthorization("AdminOnly");

// Bundle every power-sample CSV still on disk into one zip. Streamed from a temp file
// rather than built in memory: the Pi has under 1 GB of RAM and this grows with retention.
app.MapGet("/api/admin/powerlogs/download", (ILogger<Program> log) =>
{
    var dir = MachineMonitorService.PowerLogDir;
    if (!Directory.Exists(dir)) return Results.NotFound(new { error = "No Logs directory" });

    var files = Directory.GetFiles(dir, "*.csv");
    if (files.Length == 0) return Results.NotFound(new { error = "No power logs on disk" });

    var tmp = Path.Combine(Path.GetTempPath(), $"powerlogs_{Guid.NewGuid():N}.zip");
    try
    {
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            foreach (var f in files)
                zip.CreateEntryFromFile(f, Path.GetFileName(f), CompressionLevel.Optimal);
        }
        // DeleteOnClose so the temp zip is reclaimed once the response finishes.
        var stream = new FileStream(tmp, FileMode.Open, FileAccess.Read, FileShare.Read,
                                    4096, FileOptions.DeleteOnClose);
        return Results.File(stream, "application/zip",
            $"powerlogs_{DateTime.Now:yyyyMMdd_HHmmss}.zip");
    }
    catch (Exception ex)
    {
        log.LogError(ex, "Power log zip failed");
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        return Results.Problem("Could not build the archive");
    }
}).RequireAuthorization("AdminOnly");

// ── Announcements ──────────────────────────────────────────────────────────

// Tenants only: admins already know what changed and should not be prompted.
app.MapGet("/api/my/announcement", async (HttpContext ctx, AnnouncementRepository repo) =>
{
    if (ctx.User.IsInRole("Admin")) return Results.Ok(new { });
    var userId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var a = await repo.GetPendingForUserAsync(userId);
    return a is null
        ? Results.Ok(new { })
        : Results.Ok(new { a.Id, a.Title, a.Body, a.CreatedAt });
}).RequireAuthorization();

app.MapPost("/api/my/announcement/{id:int}/ack", async (
    int id, HttpContext ctx, AnnouncementRepository repo) =>
{
    var userId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    await repo.AcknowledgeAsync(id, userId);
    return Results.Ok();
}).RequireAuthorization();

app.MapGet("/api/admin/announcements", async (AnnouncementRepository repo) =>
    Results.Ok(await repo.GetAllAsync())
).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/announcements", async (AnnouncementRequest req, AnnouncementRepository repo) =>
{
    var title = (req.Title ?? "").Trim();
    var body  = (req.Body  ?? "").Trim();
    if (title.Length == 0 || body.Length == 0)
        return Results.BadRequest(new { error = "Title and body are required" });
    var id = await repo.CreateAsync(title, body);
    return Results.Ok(new { id });
}).RequireAuthorization("AdminOnly");

app.MapPut("/api/admin/announcements/{id:int}", async (
    int id, AnnouncementRequest req, AnnouncementRepository repo) =>
{
    var title = (req.Title ?? "").Trim();
    var body  = (req.Body  ?? "").Trim();
    if (title.Length == 0 || body.Length == 0)
        return Results.BadRequest(new { error = "Title and body are required" });
    await repo.UpdateAsync(id, title, body);
    return Results.Ok();
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/announcements/{id:int}/active", async (
    int id, ActiveRequest req, AnnouncementRepository repo) =>
{
    await repo.SetActiveAsync(id, req.Active);
    return Results.Ok();
}).RequireAuthorization("AdminOnly");

// ── Machine tuning (admin) ─────────────────────────────────────────────────
// Thresholds live in the DB, not appsettings.json, because the deploy script restores
// production appsettings on every release.

app.MapGet("/api/admin/tuning", (IServiceProvider sp) =>
{
    object One(string key)
    {
        var m = sp.GetRequiredKeyedService<MachineMonitorService>(key);
        var t = m.GetTuning();
        var d = MachineTuning.Default(m.MachineName);
        return new
        {
            machine = m.MachineName,
            current = t,
            defaults = d,
            legacy = MachineTuning.Legacy(m.MachineName),
            live = new { powerW = Math.Round(m.CurrentPowerW, 1), plugOn = m.PlugOn, running = m.CycleRunning }
        };
    }
    return Results.Ok(new[] { One("washer"), One("dryer") });
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/tuning", async (
    TuningRequest req, SettingsRepository settings, IServiceProvider sp, ILogger<Program> log) =>
{
    var key = req.Machine?.ToLowerInvariant();
    if (key is not ("washer" or "dryer"))
        return Results.BadRequest(new { error = "Machine must be Washer or Dryer" });

    var monitor = sp.GetRequiredKeyedService<MachineMonitorService>(key);

    // "preset" swaps the whole parameter set as well as the billing rule, so the two
    // algorithms can be compared as they actually shipped rather than half-mixed.
    var t = req.Preset?.ToLowerInvariant() switch
    {
        "legacy" => MachineTuning.Legacy(monitor.MachineName),
        "v2"     => MachineTuning.Default(monitor.MachineName),
        _        => monitor.GetTuning()
    };
    if (req.Algorithm is { Length: > 0 } a2) t.Algorithm = a2;

    // Only overwrite what was supplied, so a partial save cannot blank other fields.
    if (req.StartThresholdW      is { } a) t.StartThresholdW      = a;
    if (req.EndThresholdW        is { } b) t.EndThresholdW        = b;
    if (req.EndDelaySeconds      is { } c) t.EndDelaySeconds      = c;
    if (req.IdleWatts            is { } d) t.IdleWatts            = d;
    if (req.IdleShutoffSeconds   is { } e) t.IdleShutoffSeconds   = e;
    if (req.StartDebounceSamples is { } f) t.StartDebounceSamples = f;
    if (req.DeepOffWatts         is { } g) t.DeepOffWatts         = g;
    if (req.DeepOffSeconds       is { } h) t.DeepOffSeconds       = h;
    if (req.CoolDownGuardSeconds is { } i) t.CoolDownGuardSeconds = i;
    if (req.AntiCreaseBurstSeconds is { } j) t.AntiCreaseBurstSeconds = j;
    if (req.AntiCreaseBurstsToEnd  is { } k) t.AntiCreaseBurstsToEnd  = k;

    // Guard rails: an end threshold at or above the start threshold would make a cycle
    // end the instant it begins, and a zero delay would split every soak phase.
    if (t.StartThresholdW <= 0 || t.EndThresholdW <= 0)
        return Results.BadRequest(new { error = "Thresholds must be greater than 0 W" });
    if (t.EndThresholdW >= t.StartThresholdW)
        return Results.BadRequest(new { error = "End threshold must be below the start threshold" });
    if (t.EndDelaySeconds < 60 || t.EndDelaySeconds > 3600)
        return Results.BadRequest(new { error = "End delay must be between 60 and 3600 seconds" });
    if (t.IdleShutoffSeconds < 60 || t.IdleShutoffSeconds > 7200)
        return Results.BadRequest(new { error = "Idle shutoff must be between 60 and 7200 seconds" });
    if (t.StartDebounceSamples < 1 || t.StartDebounceSamples > 60)
        return Results.BadRequest(new { error = "Start debounce must be between 1 and 60 samples" });
    // Deep-off must sit below the end threshold, else it would fire during a normal pause.
    if (t.DeepOffWatts < 0 || t.DeepOffWatts >= t.EndThresholdW)
        return Results.BadRequest(new { error = "Deep-off watts must be below the end threshold" });
    if (t.DeepOffSeconds != 0 && (t.DeepOffSeconds < 60 || t.DeepOffSeconds > 3600))
        return Results.BadRequest(new { error = "Deep-off delay must be 0 (disabled) or 60-3600 seconds" });
    if (t.CoolDownGuardSeconds < 0 || t.CoolDownGuardSeconds > 3600)
        return Results.BadRequest(new { error = "Cool-down guard must be 0-3600 seconds" });
    // Above a minute it would start to ignore genuine short phases of a wash or dry.
    if (t.AntiCreaseBurstSeconds < 0 || t.AntiCreaseBurstSeconds > 60)
        return Results.BadRequest(new { error = "Anti-crease burst must be 0-60 seconds" });
    if (t.AntiCreaseBurstsToEnd < 1 || t.AntiCreaseBurstsToEnd > 20)
        return Results.BadRequest(new { error = "Anti-crease bursts to end must be 1-20" });

    var p = $"machine:{monitor.MachineName}:";
    await settings.SetManyAsync(new Dictionary<string, string>
    {
        [p + "StartThresholdW"]      = t.StartThresholdW.ToString(CultureInfo.InvariantCulture),
        [p + "EndThresholdW"]        = t.EndThresholdW.ToString(CultureInfo.InvariantCulture),
        [p + "EndDelaySeconds"]      = t.EndDelaySeconds.ToString(CultureInfo.InvariantCulture),
        [p + "IdleWatts"]            = t.IdleWatts.ToString(CultureInfo.InvariantCulture),
        [p + "IdleShutoffSeconds"]   = t.IdleShutoffSeconds.ToString(CultureInfo.InvariantCulture),
        [p + "StartDebounceSamples"] = t.StartDebounceSamples.ToString(CultureInfo.InvariantCulture),
        [p + "DeepOffWatts"]         = t.DeepOffWatts.ToString(CultureInfo.InvariantCulture),
        [p + "DeepOffSeconds"]       = t.DeepOffSeconds.ToString(CultureInfo.InvariantCulture),
        [p + "CoolDownGuardSeconds"] = t.CoolDownGuardSeconds.ToString(CultureInfo.InvariantCulture),
        [p + "AntiCreaseBurstSeconds"] = t.AntiCreaseBurstSeconds.ToString(CultureInfo.InvariantCulture),
        [p + "AntiCreaseBurstsToEnd"]  = t.AntiCreaseBurstsToEnd.ToString(CultureInfo.InvariantCulture),
        [p + "Algorithm"]            = t.IsLegacy ? "legacy" : "v2"
    });

    monitor.ApplyTuning(t);   // takes effect on the next poll, no restart needed
    log.LogWarning("{Machine} tuning updated by admin", monitor.MachineName);
    return Results.Ok(new { message = $"{monitor.MachineName} updated", tuning = t });
}).RequireAuthorization("AdminOnly");

// How many traces are available, so the UI can label the button honestly.
app.MapGet("/api/admin/powerlogs/info", () =>
{
    var dir = MachineMonitorService.PowerLogDir;
    if (!Directory.Exists(dir)) return Results.Ok(new { count = 0, bytes = 0L });
    var files = Directory.GetFiles(dir, "*.csv");
    return Results.Ok(new { count = files.Length, bytes = files.Sum(f => new FileInfo(f).Length) });
}).RequireAuthorization("AdminOnly");

// ── Consumption ────────────────────────────────────────────────────────────

// ── Cycle reports ──────────────────────────────────────────────────────────

// A tenant disputes one of their own cycles. Admins may report any cycle.
app.MapPost("/api/cycles/{id:int}/report", async (
    int id,
    HttpContext ctx,
    ReportRequest req,
    ConsumptionRepository cycles,
    CycleReportRepository reports,
    CycleReportService notifier) =>
{
    var userId  = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var isAdmin = ctx.User.IsInRole("Admin");

    var comment = (req.Comment ?? "").Trim();
    if (comment.Length == 0)   return Results.BadRequest(new { error = "Comment is required" });
    if (comment.Length > 1000) return Results.BadRequest(new { error = "Comment is too long (max 1000)" });

    var record = await cycles.GetByIdAsync(id);
    if (record is null) return Results.NotFound(new { error = "Cycle not found" });

    // Ownership check: a tenant must not be able to report — or thereby expose — someone
    // else's cycle by guessing an id.
    if (!isAdmin && record.UserId != userId)
        return Results.Forbid();

    if (await reports.HasActiveForRecordAsync(id))
        return Results.Conflict(new { error = "This cycle is already reported and under review" });

    var reportId = await reports.CreateAsync(id, userId, comment);

    // Fire-and-forget: a slow or failed Telegram send must not fail the tenant's request.
    _ = notifier.SendAsync(reportId);

    return Results.Ok(new { reportId });
}).RequireAuthorization();

app.MapGet("/api/admin/reports", async (CycleReportRepository reports) =>
    Results.Ok(await reports.GetOpenAsync())
).RequireAuthorization("AdminOnly");

// Resolve a dispute from the admin panel. Goes through the same service as the Telegram
// buttons so both paths apply identical rules and produce identical audit text.
app.MapPost("/api/admin/reports/{id:int}/action", async (
    int id, ResolveReportRequest req, CycleReportService svc) =>
{
    var action = (req.Action ?? "").ToLowerInvariant();
    CycleReportService.ActionResult result = action switch
    {
        "delete"  => await svc.ApplyAsync(id, "delc"),
        "dismiss" => await svc.ApplyAsync(id, "ok"),
        "trim"    => req.Minutes is > 0
                        ? await svc.CutAsync(id, req.Minutes.Value)
                        : new CycleReportService.ActionResult("Invalid", "Minutes must be greater than 0", null),
        _ => new CycleReportService.ActionResult("Invalid", "Unknown action", null)
    };
    return Results.Ok(new { message = result.Toast });
}).RequireAuthorization("AdminOnly");

// A tenant's own reports, so they can see what the admin decided. Scoped by claim.
app.MapGet("/api/my/reports", async (HttpContext ctx, CycleReportRepository reports) =>
{
    var userId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var mine   = await reports.GetByUserAsync(userId);
    return Results.Ok(mine.Select(r => new
    {
        r.Id, r.RecordId, r.Status, r.Comment, r.Resolution, r.CreatedAt, r.ResolvedAt,
        r.MachineType, r.StartTime
    }));
}).RequireAuthorization();

app.MapPut("/api/account/password", async (HttpContext ctx, UserRepository users, ChangePasswordRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.CurrentPassword) || string.IsNullOrWhiteSpace(req.NewPassword))
        return Results.BadRequest(new { error = "All fields required" });

    if (req.NewPassword.Length < 6)
        return Results.BadRequest(new { error = "Password must be at least 6 characters" });

    var userId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var user   = await users.GetByIdAsync(userId);
    if (user == null) return Results.NotFound();

    if (!BCrypt.Net.BCrypt.Verify(req.CurrentPassword, user.PasswordHash))
        return Results.BadRequest(new { error = "Current password is incorrect" });

    await users.UpdatePasswordAsync(userId, BCrypt.Net.BCrypt.HashPassword(req.NewPassword));
    return Results.Ok(new { message = "Password updated" });
}).RequireAuthorization();

app.MapGet("/api/consumption/mystats/{month}", async (HttpContext ctx, ConsumptionRepository repo, string month) =>
{
    var userId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    return Results.Ok(await repo.GetUserStatsAsync(userId, month));
}).RequireAuthorization();

app.MapGet("/api/consumption/my", async (HttpContext ctx, ConsumptionRepository repo) =>
{
    var userId = int.Parse(ctx.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
    return Results.Ok(await repo.GetByUserAsync(userId));
}).RequireAuthorization();

app.MapGet("/api/consumption/all", async (ConsumptionRepository repo) =>
    Results.Ok(await repo.GetAllAsync())
).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/consumption/{id:int}/merge-energy", async (
    int id,
    ConsumptionRepository repo,
    [FromKeyedServices("washer")] ITapoService washerTapo,
    [FromKeyedServices("dryer")]  ITapoService dryerTapo) =>
{
    var record = await repo.GetByIdAsync(id);
    if (record == null)
        return Results.NotFound(new { error = "Record not found" });
    if (record.EndTime == null)
        return Results.BadRequest(new { error = "Cycle has not ended yet" });

    var tapo = record.MachineType == "Dryer" ? dryerTapo : washerTapo;
    //var energyKWh = await tapo.GetEnergyDataAsync(record.StartTime, record.EndTime.Value);

    //await repo.MergeEnergyAsync(id, energyKWh);

    //return Results.Ok(new { id, energyKWh, energyMerged = true });

    return Results.Ok("Not implemented");
}).RequireAuthorization("AdminOnly");

// ── Admin: Power Logs ──────────────────────────────────────────────────────

app.MapGet("/api/admin/powerlogs", (
    [FromKeyedServices("washer")] MachineMonitorService washer,
    [FromKeyedServices("dryer")]  MachineMonitorService dryer) =>
{
    var logDir = Path.Combine(AppContext.BaseDirectory, "PowerLogs");
    if (!Directory.Exists(logDir))
        return Results.Ok(Array.Empty<object>());

    var files = Directory.GetFiles(logDir, "*.csv")
        .Select(path =>
        {
            var name   = Path.GetFileNameWithoutExtension(path); // Washer_20260327_143022
            var parts  = name.Split('_', 2);
            var machine = parts.Length > 0 ? parts[0] : "Unknown";

            // Parse start time from filename
            DateTime? cycleStart = null;
            if (parts.Length == 2 &&
                DateTime.TryParseExact(parts[1], "yyyyMMdd_HHmmss",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var dt))
                cycleStart = dt.ToUniversalTime();

            // Read file to gather stats
            double peakW = 0, totalW = 0, durationSec = 0;
            int rows = 0;
            try
            {
                foreach (var line in File.ReadLines(path).Skip(1)) // skip header
                {
                    var cols = line.Split(',');
                    if (cols.Length >= 3 &&
                        double.TryParse(cols[1], System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture, out var elap) &&
                        double.TryParse(cols[2], System.Globalization.NumberStyles.Any,
                            System.Globalization.CultureInfo.InvariantCulture, out var pw))
                    {
                        rows++;
                        totalW      += pw;
                        if (pw > peakW) peakW = pw;
                        if (elap > durationSec) durationSec = elap;
                    }
                }
            }
            catch { /* skip unreadable files */ }

            var startThreshW = machine == "Dryer" ? dryer.StartThresholdW : washer.StartThresholdW;

            return (object)new
            {
                filename        = Path.GetFileName(path),
                machine,
                cycleStart,
                sampleCount     = rows,
                durationMinutes = Math.Round(durationSec / 60.0, 1),
                peakWatts       = Math.Round(peakW, 1),
                avgWatts        = rows > 0 ? Math.Round(totalW / rows, 1) : 0.0,
                startThresholdW = startThreshW
            };
        })
        .OrderByDescending(x => ((dynamic)x).cycleStart)
        .ToList();

    return Results.Ok(files);
}).RequireAuthorization("AdminOnly");

app.MapGet("/api/admin/powerlogs/{filename}", (string filename) =>
{
    // Sanitise — filename only, no path traversal
    if (filename.Contains('/') || filename.Contains('\\') || filename.Contains(".."))
        return Results.BadRequest();

    var logDir   = Path.Combine(AppContext.BaseDirectory, "PowerLogs");
    var filePath = Path.Combine(logDir, filename);

    if (!File.Exists(filePath))
        return Results.NotFound();

    var rows = new List<object>();
    foreach (var line in File.ReadLines(filePath).Skip(1))
    {
        var cols = line.Split(',');
        if (cols.Length >= 3 &&
            double.TryParse(cols[1], System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var elap) &&
            double.TryParse(cols[2], System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var pw))
        {
            rows.Add(new { elapsedMin = Math.Round(elap / 60.0, 2), powerW = pw });
        }
    }

    return Results.Ok(rows);
}).RequireAuthorization("AdminOnly");

app.MapGet("/api/admin/powerlogs/raw/{filename}", (string filename) =>
{
    if (filename.Contains('/') || filename.Contains('\\') || filename.Contains(".."))
        return Results.BadRequest();

    var path = Path.Combine(AppContext.BaseDirectory, "PowerLogs", filename);
    if (!File.Exists(path)) return Results.NotFound();

    return Results.File(File.ReadAllBytes(path), "text/csv", filename);
}).RequireAuthorization("AdminOnly");

// ── Admin: Monthly energy comparison (DB totals vs device live month reading) ──
app.MapGet("/api/admin/energy-comparison", async (
    ConsumptionRepository repo,
    [FromKeyedServices("washer")] ITapoService washerTapo,
    [FromKeyedServices("dryer")]  ITapoService dryerTapo) =>
{
    var monthly = await repo.GetMonthlyTotalsAsync();
    var currentMonth = DateTime.UtcNow.ToString("yyyy-MM");

    var washerDevice = 0.0;
    var dryerDevice  = 0.0;
    try { washerDevice = await washerTapo.GetMonthEnergyAsync(); } catch { }
    try { dryerDevice  = await dryerTapo.GetMonthEnergyAsync();  } catch { }

    return Results.Ok(new
    {
        currentMonth,
        deviceCurrentMonth = new { washerKwh = washerDevice, dryerKwh = dryerDevice },
        monthly             // grouped by month + machine type from DB
    });
}).RequireAuthorization("AdminOnly");

// ── Admin: Financial summary (all-time billed, collected, real electricity cost) ──
app.MapGet("/api/admin/financial-summary", async (SqliteDb db, PaymentRepository payments, TariffRepository tariffs) =>
{
    using var conn = db.GetConnection();
    await conn.OpenAsync();

    var cmd = conn.CreateCommand();
    cmd.CommandText = $"""
        SELECT COALESCE(SUM({BillingRules.ChargeSql("c")}), 0) AS TotalBilled
        FROM ConsumptionRecords c
        JOIN Users u ON u.Id = c.UserId
        WHERE u.IsAdmin = 0 AND {BillingRules.BillableSql("c")}
    """;
    var totalBilled    = Math.Round(Convert.ToDouble(await cmd.ExecuteScalarAsync()), 2);
    var totalCollected = await payments.GetTotalCollectedAsync();
    var cost           = await tariffs.GetAllTimeCostAsync();

    return Results.Ok(new
    {
        totalKwh   = cost.Kwh,          // tenants' cycles since costs start; the admin's are left out
        energyCost = cost.EnergyCost,
        fixedCost  = cost.FixedCost,
        realCost   = cost.Total,
        costSince  = cost.From,
        totalBilled,
        totalCollected,
        profit     = Math.Round(totalCollected - cost.Total, 2)
    });
}).RequireAuthorization("AdminOnly");

// ── Admin: electricity tariffs and costs ──────────────────────────────────
app.MapGet("/api/admin/tariffs", async (TariffRepository tariffs) =>
{
    var list = await tariffs.GetAllAsync();
    var today = DateOnly.FromDateTime(DateTime.UtcNow);
    return Results.Ok(new { tariffs = list, currentId = ElectricityCosts.On(list, today)?.Id });
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/tariffs", async (TariffRequest req, TariffRepository tariffs) =>
{
    if (!DateOnly.TryParseExact(req.ValidFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
        return Results.BadRequest(new { error = "Start date must be yyyy-MM-dd" });
    var today = DateOnly.FromDateTime(DateTime.UtcNow);
    if (from < new DateOnly(2000, 1, 1) || from > today.AddYears(1))
        return Results.BadRequest(new { error = "Start date must be within a year from today" });
    if (req.PricePerKwh is not { } price || price < 0 || price > 5)
        return Results.BadRequest(new { error = "Price per kWh must be between €0 and €5" });
    if (req.FixedPerMonth is not { } fixedCharge || fixedCharge < 0 || fixedCharge > 1000)
        return Results.BadRequest(new { error = "Fixed charge must be between €0 and €1000 a month" });
    var notes = string.IsNullOrWhiteSpace(req.Notes) ? null : req.Notes.Trim();
    if (notes?.Length > 200)
        return Results.BadRequest(new { error = "Note must be 200 characters or fewer" });

    var id = await tariffs.SaveAsync(from, Math.Round(price, 4), Math.Round(fixedCharge, 2), notes);
    return Results.Ok(new { id, message = $"Prices from {from:d MMM yyyy} saved" });
}).RequireAuthorization("AdminOnly");

app.MapDelete("/api/admin/tariffs/{id:int}", async (int id, TariffRepository tariffs) =>
    await tariffs.DeleteAsync(id)
        ? Results.Ok(new { message = "Prices deleted" })
        : Results.BadRequest(new { error = "Keep at least one set of prices" })
).RequireAuthorization("AdminOnly");

// ── Admin: the hourly rate tenants pay ──────────────────────────────────────
// Each rate applies to cycles that start on or after it. A new rate starts now or on a
// future day, and only a rate no cycle has started under can be changed or deleted, so
// nothing that already ran ever changes price.
app.MapGet("/api/admin/rates", async (BillingRateRepository rates, TariffRepository tariffs) =>
{
    var list   = await rates.GetAllAsync();
    var unused = await rates.GetUnusedIdsAsync();
    var now    = BillingRules.Key(DateTime.UtcNow);
    var today  = DateOnly.FromDateTime(DateTime.UtcNow);
    var current = list.LastOrDefault(r => string.CompareOrdinal(r.ValidFrom, now) <= 0);

    // Last full month's usage, to preview what a new rate would bring in against the
    // electricity it took.
    var last = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
    var (blocks, charged) = await rates.GetMonthUsageAsync(last.Year, last.Month);
    var cost = await tariffs.GetMonthCostAsync(last.Year, last.Month);

    return Results.Ok(new
    {
        rates = list.Select(r => new
        {
            r.Id, r.ValidFrom, r.PerHour, r.Notes,
            startsUtc = r.StartsUtc().ToString("o"),
            status    = string.CompareOrdinal(r.ValidFrom, now) > 0 ? "upcoming" : r == current ? "current" : "past",
            deletable = unused.Contains(r.Id)
        }),
        today   = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        preview = new { month = last.ToString("yyyy-MM", CultureInfo.InvariantCulture), blocks, charged, electricity = cost.Total }
    });
}).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/rates", async (RateRequest req, BillingRateRepository rates) =>
{
    if (!DateOnly.TryParseExact(req.ValidFrom, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
        return Results.BadRequest(new { error = "Start date must be yyyy-MM-dd" });
    if (day > DateOnly.FromDateTime(DateTime.UtcNow).AddYears(2))
        return Results.BadRequest(new { error = "Start date must be within two years" });
    if (req.PerHour is not { } perHour || perHour < 0.05 || perHour > 20)
        return Results.BadRequest(new { error = "Rate must be between €0.05 and €20 per started hour" });
    var notes = string.IsNullOrWhiteSpace(req.Notes) ? null : req.Notes.Trim();
    if (notes?.Length > 200)
        return Results.BadRequest(new { error = "Note must be 200 characters or fewer" });

    var price = Math.Round(perHour, 2);
    var (validFrom, error) = await rates.SaveAsync(day, price, notes);
    if (error is not null) return Results.BadRequest(new { error });
    var when = validFrom!.Length > 10 ? "now on" : $"{day:d MMM yyyy}";
    return Results.Ok(new { message = $"{BillingRules.Eur(price)} per started hour from {when} saved" });
}).RequireAuthorization("AdminOnly");

app.MapDelete("/api/admin/rates/{id:int}", async (int id, BillingRateRepository rates) =>
    await rates.DeleteAsync(id)
        ? Results.Ok(new { message = "Rate deleted" })
        : Results.BadRequest(new { error = "Only a rate no cycle has started under can be deleted" })
).RequireAuthorization("AdminOnly");

// What one month's electricity cost: the month so far while it is still running.
app.MapGet("/api/admin/costs/{month}", async (string month, TariffRepository tariffs) =>
    DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first)
        ? Results.Ok(await tariffs.GetMonthCostAsync(first.Year, first.Month))
        : Results.BadRequest(new { error = "Month must be yyyy-MM" })
).RequireAuthorization("AdminOnly");

app.MapPost("/api/admin/backup", async (IConfiguration config, ILogger<Program> logger) =>
{
    // The script ships with the app (Scripts/backup-db.sh, published next to the binary),
    // so deploy.ps1 installs it on every release. Backup:ScriptPath overrides the location.
    var script = config["Backup:ScriptPath"];
    if (string.IsNullOrWhiteSpace(script))
        script = Path.Combine(AppContext.BaseDirectory, "backup-db.sh");
    if (!File.Exists(script))
        return Results.Problem($"Backup script not found: {script}. Redeploy with deploy.ps1, or set Backup:ScriptPath in appsettings.json.", statusCode: 500);
    try
    {
        var psi = new System.Diagnostics.ProcessStartInfo("bash", script)
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        var ok = proc.ExitCode == 0;
        if (ok) logger.LogInformation("Manual backup succeeded");
        else    logger.LogWarning("Manual backup failed (exit {Code}): {Err}", proc.ExitCode, stderr);
        return ok
            ? Results.Ok(new { success = true, output = stdout.Trim() })
            : Results.Problem(stderr.Trim().Length > 0 ? stderr.Trim() : "Backup script exited with error", statusCode: 500);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Manual backup exception");
        return Results.Problem(ex.Message, statusCode: 500);
    }
}).RequireAuthorization("AdminOnly");

// ── Pages ──────────────────────────────────────────────────────────────────
app.MapRazorPages();
app.Run();

record LoginRequest(string Username, string Password);
record CreateUserRequest(string Username, string Password, string? Apartment, bool IsAdmin);
record UpdateUserRequest(string? Username, string? Apartment, bool IsAdmin, string? NewPassword);
record ChangePasswordRequest(string CurrentPassword, string NewPassword);
record ManualCycleRequest(int UserId, string Machine, DateTime StartTime, DateTime EndTime);
record EntryRequest(string? Kind, double Amount, string? Date, string? Notes);
record TariffRequest(string? ValidFrom, double? PricePerKwh, double? FixedPerMonth, string? Notes);
record RateRequest(string? ValidFrom, double? PerHour, string? Notes);
record ReportRequest(string? Comment);
record AnnouncementRequest(string? Title, string? Body);
record ActiveRequest(bool Active);
record ResolveReportRequest(string? Action, int? Minutes);
record TuningRequest(string? Machine, double? StartThresholdW, double? EndThresholdW,
                     int? EndDelaySeconds, double? IdleWatts, int? IdleShutoffSeconds,
                     int? StartDebounceSamples, double? DeepOffWatts, int? DeepOffSeconds,
                     int? CoolDownGuardSeconds, int? AntiCreaseBurstSeconds, int? AntiCreaseBurstsToEnd,
                     string? Algorithm, string? Preset);
