using CncDash.Server.Api;
using CncDash.Server.Data;
using CncDash.Server.Data.Entities;
using CncDash.Server.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Data.Sqlite;
using System.Data;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

var dbPath = builder.Configuration["CncDash:DbPath"]
             ?? Environment.GetEnvironmentVariable("CNC_DASH_DB")
             ?? Path.Combine(builder.Environment.ContentRootPath, "data", "cncdash.db");
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

builder.Services.AddSingleton<JsonOptionsProvider>();
builder.Services.AddSingleton<MachineResolver>();
builder.Services.AddDbContext<CncDbContext>(o => o.UseSqlite($"Data Source={dbPath}"));
builder.Services.AddSingleton<MetricsEngine>();
builder.Services.AddHttpClient("alarmfeed");
builder.Services.AddSingleton<AlarmFeedService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AlarmFeedService>());
builder.Services.AddSingleton<ShiftHistoryService>();
builder.Services.AddHttpClient();
builder.Services.AddHostedService<LivenessAlertService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ShiftHistoryService>());

builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/dashboard/admin/login";
        o.ExpireTimeSpan = TimeSpan.FromDays(7);
        o.SlidingExpiration = true;
    });
builder.Services.AddAuthorization();

builder.Services.AddRazorPages();
var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<CncDbContext>();
    db.Database.EnsureCreated();

    // additive schema patch for existing databases created before the new
    // columns existed (EnsureCreated only builds fresh DBs)
    var sqconn = (SqliteConnection)db.Database.GetDbConnection();
    if (sqconn.State != ConnectionState.Open) await sqconn.OpenAsync();
    await EnsureColumnAsync(sqconn, "MachineConfigs", "SpindleStopDelaySeconds", "INTEGER NOT NULL DEFAULT 30");
    await EnsureColumnAsync(sqconn, "MachineConfigs", "ProbeToolNumber", "INTEGER NOT NULL DEFAULT 1");
    await EnsureColumnAsync(sqconn, "MachineConfigs", "PartsThisShiftOverride", "INTEGER NULL");
    await EnsureColumnAsync(sqconn, "Samples", "TotalCuttingTime", "REAL NULL");
    await EnsureColumnAsync(sqconn, "Samples", "Runtime", "REAL NULL");
    await EnsureColumnAsync(sqconn, "Samples", "TotalRuntime", "REAL NULL");
    // new table (EnsureCreated never alters an existing database)
    using (var create = sqconn.CreateCommand())
    {
        create.CommandText = @"CREATE TABLE IF NOT EXISTS ""AgentItems"" (
            ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_AgentItems"" PRIMARY KEY AUTOINCREMENT,
            ""MachineId"" TEXT NOT NULL,
            ""DataItemId"" TEXT NOT NULL,
            ""Mapped"" INTEGER NOT NULL,
            ""LastSeenUtc"" TEXT NOT NULL
        );";
        await create.ExecuteNonQueryAsync();
    }
    using (var idx = sqconn.CreateCommand())
    {
        idx.CommandText = @"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_AgentItems_MachineId_DataItemId"" ON ""AgentItems"" (""MachineId"", ""DataItemId"");";
        await idx.ExecuteNonQueryAsync();
    }
    await EnsureColumnAsync(sqconn, "Samples", "FeedCmd", "REAL NULL");
    await EnsureColumnAsync(sqconn, "Samples", "XAct", "REAL NULL");
    await EnsureColumnAsync(sqconn, "Samples", "YAct", "REAL NULL");
    await EnsureColumnAsync(sqconn, "Samples", "ZAct", "REAL NULL");
    await EnsureColumnAsync(sqconn, "Samples", "Line", "INTEGER NULL");
    await EnsureColumnAsync(sqconn, "Samples", "Block", "TEXT NULL");
    await EnsureColumnAsync(sqconn, "Samples", "CommonVars", "TEXT NULL");
    await EnsureColumnAsync(sqconn, "Samples", "StationsOn", "INTEGER NULL");
    await EnsureColumnAsync(sqconn, "Samples", "PartsTally", "REAL NULL");
    await EnsureColumnAsync(sqconn, "MachineConfigs", "PartsTallyVarIndex", "INTEGER NOT NULL DEFAULT 41");
    await EnsureColumnAsync(sqconn, "MachineConfigs", "CycleVarIndex", "INTEGER NOT NULL DEFAULT 0");
    await EnsureColumnAsync(sqconn, "ShiftHistories", "OpenResetUtc", "TEXT NULL");
    await EnsureColumnAsync(sqconn, "ShiftHistories", "CloseResetUtc", "TEXT NULL");
    await EnsureColumnAsync(sqconn, "ShiftHistories", "PartName", "TEXT NULL");
    await EnsureColumnAsync(sqconn, "ShiftHistories", "Program", "TEXT NULL");
    await EnsureColumnAsync(sqconn, "ShiftHistories", "FirstCycleStartUtc", "TEXT NULL");
    await EnsureColumnAsync(sqconn, "ShiftHistories", "LastCycleEndUtc", "TEXT NULL");
    await EnsureColumnAsync(sqconn, "Machines", "LastSeenAtUtc", "TEXT NULL");

    // ShiftHistories table: EnsureCreated only builds fresh DBs; create if absent
    await db.Database.ExecuteSqlRawAsync(@"CREATE TABLE IF NOT EXISTS ""ShiftHistories"" (
        ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_ShiftHistories"" PRIMARY KEY AUTOINCREMENT,
        ""MachineId"" TEXT NOT NULL,
        ""ShiftNumber"" INTEGER NOT NULL,
        ""LocalDate"" TEXT NOT NULL,
        ""StartUtc"" TEXT NOT NULL,
        ""EndUtc"" TEXT NOT NULL,
        ""PartsAtStart"" INTEGER NOT NULL,
        ""PartsAtEnd"" INTEGER NOT NULL,
        ""PartsCount"" INTEGER NOT NULL,
        ""CapturedUtc"" TEXT NOT NULL,
        ""AnchorsJson"" TEXT NULL,
        ""OpenResetUtc"" TEXT NULL,
        ""CloseResetUtc"" TEXT NULL,
        ""PartName"" TEXT NULL,
        ""Program"" TEXT NULL,
        ""FirstCycleStartUtc"" TEXT NULL,
        ""LastCycleEndUtc"" TEXT NULL
    )");
    await EnsureColumnAsync(sqconn, "MachineConfigs", "StationsVarIndex", "INTEGER NOT NULL DEFAULT 40");
    await EnsureColumnAsync(sqconn, "MachineConfigs", "PartNameVarIndex", "INTEGER NOT NULL DEFAULT 65");
    await EnsureColumnAsync(sqconn, "MachineConfigs", "QuotaParts", "INTEGER NOT NULL DEFAULT 48");
    await EnsureColumnAsync(sqconn, "MachineConfigs", "NtfyTopic", "TEXT NULL");
    if (sqconn.State == ConnectionState.Open) await sqconn.CloseAsync();

    if (!await db.Machines.AnyAsync())
    {
        // Seed only when explicitly requested (first run) so ingest is testable
        // immediately; real machines are added via /dashboard/admin.
        var seedUser = Environment.GetEnvironmentVariable("CNC_DASH_SEED_MACHINE");
        if (!string.IsNullOrEmpty(seedUser))
        {
            var key = Convert.ToHexString(
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            db.Machines.Add(new Machine
            {
                Id = seedUser,
                ApiKey = key,
                DisplayName = seedUser.ToUpperInvariant(),
                CreatedAtUtc = DateTime.UtcNow,
                Config = new MachineConfig { MachineId = seedUser },
            });
            await db.SaveChangesAsync();
            Console.WriteLine($"[seed] machine '{seedUser}' created. API key: {key}");
        }
    }
}

app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/healthz", async (CncDbContext db) =>
    await db.Database.CanConnectAsync()
        ? Results.Ok(new { status = "ok", utc = DateTime.UtcNow })
        : Results.StatusCode(503));

app.MapIngest();

app.MapGet("/api/status/{segment}", async (string segment, MachineResolver resolver, MetricsEngine engine) =>
{
    var resolved = await resolver.ResolveAsync(segment);
    if (resolved?.Machine is not { } machine)
    {
        return resolved is not null && resolved.AmbiguousCandidates is { Count: > 0 } list
            ? Results.Conflict(new { ambiguous = list })
            : Results.NotFound();
    }
    var status = await engine.ComputeAsync(machine.Id);
    return status is null ? Results.NotFound() : Results.Ok(status);
});

// latest ntfy post on the MACHINE'S alarm topic (server-side subscription via
// AlarmFeedService, one topic per machine); null body when the topic has
// nothing recent. Without ?machine= it falls back to the first machine.
// the agent's real data-item inventory for a machine: every id it published
// and whether the collector could map it. A missing dashboard feature is
// attributable to the agent (id never published) vs the collector (published
// but unmapped) without touching the machine box.
app.MapGet("/api/agentitems/{segment}", async (string segment, MachineResolver resolver, CncDbContext db) =>
{
    var resolved = await resolver.ResolveAsync(segment);
    if (resolved?.Machine is not { } machine) return Results.NotFound();
    var rows = await db.AgentItems.AsNoTracking()
        .Where(a => a.MachineId == machine.Id)
        .OrderBy(a => a.Mapped).ThenBy(a => a.DataItemId)
        .ToListAsync();
    return Results.Ok(new
    {
        machine = machine.Id,
        total = rows.Count,
        mapped = rows.Count(r => r.Mapped),
        unmapped = rows.Count(r => !r.Mapped),
        items = rows.Select(r => new { r.DataItemId, r.Mapped, r.LastSeenUtc }),
    });
});

app.MapGet("/api/alarmfeed", async (string? machine, AlarmFeedService feed, CncDbContext db) =>
{
    var id = machine?.Trim();
    if (string.IsNullOrEmpty(id))
    {
        id = await db.Machines.AsNoTracking().OrderBy(m => m.Id).Select(m => m.Id).FirstOrDefaultAsync();
        if (string.IsNullOrEmpty(id)) return Results.NotFound();
    }
    var snap = feed.Snapshot(id);
    return snap is null ? Results.NotFound() : Results.Ok(snap);
});

// captured shift history for a machine — newest first, optional limit
app.MapGet("/api/shifthistory/{machineId}", async (string machineId, int? limit, IServiceScopeFactory scopes) =>
{
    using var scope = scopes.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<CncDbContext>();
    var m = await db.Machines.AsNoTracking().FirstOrDefaultAsync(x => x.Id == machineId);
    var tz = ShiftEngine.GetTz(m?.Config?.TimeZone ?? "America/New_York");
    var raw = await db.ShiftHistories.AsNoTracking()
        .Where(h => h.MachineId == machineId)
        .OrderByDescending(h => h.StartUtc)
        .Take(limit is > 0 and < 100 ? limit.Value : 14)
        .ToListAsync();

    // format AFTER the query — local functions can't be used inside an EF
    // expression tree
    var rows = raw.Select(h => new
    {
        localDate = h.LocalDate.ToString("yyyy-MM-dd"),
        shift = h.ShiftNumber,
        startUtc = h.StartUtc,
        endUtc = h.EndUtc,
        // ACTUAL machine boundaries (tally resets) — null if not observed
        openResetUtc = h.OpenResetUtc,
        closeResetUtc = h.CloseResetUtc,
        // DISPLAY STRINGS, pre-formatted in the MACHINE's local time by the
        // server. The browser must NOT do date math on these — a naive
        // new Date() reinterprets them in the viewer's zone (4h off).
        startLocal = FmtLocal(h.StartUtc, tz),
        endLocal = FmtLocal(h.EndUtc, tz),
        openResetLocal = h.OpenResetUtc == null ? null : FmtLocal(h.OpenResetUtc.Value, tz),
        closeResetLocal = h.CloseResetUtc == null ? null : FmtLocal(h.CloseResetUtc.Value, tz),
        // the window we display: first cycle start -> last cycle end
        firstCycleStartLocal = h.FirstCycleStartUtc == null ? null : FmtLocal(h.FirstCycleStartUtc.Value, tz),
        lastCycleEndLocal = h.LastCycleEndUtc == null ? null : FmtLocal(h.LastCycleEndUtc.Value, tz),
        partName = h.PartName,
        program = h.Program,
        parts = h.PartsCount,
    }).ToList();
    return rows.Count == 0 ? Results.NotFound() : Results.Ok(rows);
});

// format a UTC instant as a display string in the MACHINE's local time
// ("Mon Oct 20 07:28" / "14:53") — the browser prints it verbatim
static string FmtLocal(DateTime utc, TimeZoneInfo tz)
{
    var l = TimeZoneInfo.ConvertTimeFromUtc(utc, tz);
    return l.ToString("ddd MMM dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}

// liveness: is the box pushing data within the last 15 minutes?
app.MapGet("/api/liveness/{machineId}", async (string machineId, CncDash.Server.Data.CncDbContext db) =>
{
    var m = await db.Machines.AsNoTracking().FirstOrDefaultAsync(x => x.Id == machineId);
    if (m is null) return Results.NotFound();
    var lastSample = await db.Samples.AsNoTracking()
        .Where(s => s.MachineId == machineId)
        .MaxAsync(s => (DateTime?)s.TsUtc);
    var anchor = m.LastSeenAtUtc ?? lastSample;
    if (anchor is null)
        return Results.Ok(new { alive = (bool?)null, lastSampleUtc = (DateTime?)null, lastSeenUtc = (DateTime?)null, staleMinutes = (int?)null, reason = "never reported" });
    var staleMin = (DateTime.UtcNow - anchor.Value).TotalMinutes;
    var alive = staleMin < 15.0;
    return Results.Ok(new
    {
        alive,
        lastSampleUtc = lastSample,
        lastSeenUtc = m.LastSeenAtUtc,
        staleMinutes = (int)Math.Round(staleMin),
        reason = alive ? "ok" : "stale: no accepted ingest in " + (int)Math.Round(staleMin) + " minutes",
    });
});

app.MapRazorPages();

app.Run();

static async Task EnsureColumnAsync(SqliteConnection conn, string table, string column, string decl)
{
    using var cmd = conn.CreateCommand();
    cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
    if (Convert.ToInt32(await cmd.ExecuteScalarAsync()) == 0)
    {
        cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {decl}";
        await cmd.ExecuteNonQueryAsync();
        Console.WriteLine($"[schema] {table}.{column} added ({decl})");
    }
}