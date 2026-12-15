using Microsoft.EntityFrameworkCore;
using CncDash.Server.Data;

namespace CncDash.Server.Services;

/// <summary>
/// Self-contained (no agent/cron) liveness monitor: every 3 minutes, check each
/// machine's LastSeenAtUtc; if stale > 15 minutes, POST a high-priority
/// notification to the "cnc-alters" ntfy topic (dedupe: one alert per hour per
/// machine while still stale). Base URL and topic come from config
/// "Ntfy:BaseUrl" / "Ntfy:AlertTopic" with sensible defaults.
/// </summary>
public class LivenessAlertService : BackgroundService
{
    private readonly IServiceProvider _sp;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<LivenessAlertService> _logger;
    private readonly string _baseUrl;
    private readonly string _topic;
    // machineId -> last alert timestamp
    private readonly Dictionary<string, DateTime> _lastAlerted = new();
    private readonly TimeSpan _checkEvery = TimeSpan.FromMinutes(3);
    private readonly TimeSpan _alertCoolDown = TimeSpan.FromMinutes(60);
    private readonly TimeSpan _staleThreshold = TimeSpan.FromMinutes(15);

    public LivenessAlertService(IServiceProvider sp, IHttpClientFactory http,
        IConfiguration cfg, ILogger<LivenessAlertService> logger)
    {
        _sp = sp;
        _http = http;
        _logger = logger;
        _baseUrl = (cfg["Ntfy:BaseUrl"] ?? "https://ntfy.fehustn.cc").TrimEnd('/');
        _topic = (cfg["Ntfy:AlertTopic"] ?? "cnc-alerts").Trim('/');
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // first tick delayed to allow app init
        await Task.Delay(TimeSpan.FromSeconds(30), ct);

        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (Exception ex) { _logger.LogError(ex, "liveness alert tick failed"); }
            try { await Task.Delay(_checkEvery, ct); } catch (OperationCanceledException) { }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        // sentinel pause: if /opt/cncdash/data/alerts.disabled exists and the
        // parsed expiry is in the future, skip alerting. Expired files self-clean.
        var sentinel = "/opt/cncdash/data/alerts.disabled";
        try
        {
            if (File.Exists(sentinel))
            {
                var txt = File.ReadAllText(sentinel).Trim();
                if (DateTime.TryParse(txt, null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var expiry)
                    && expiry > DateTime.UtcNow)
                {
                    _logger.LogInformation("liveness alerts paused until {Expiry}", expiry);
                    return;
                }
                File.Delete(sentinel);
            }
        }
        catch { }

        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CncDbContext>();

        var machines = await db.Machines.AsNoTracking().ToListAsync(ct);
        foreach (var m in machines)
        {
            var now = DateTime.UtcNow;
            var anchor = m.LastSeenAtUtc;
            if (anchor is null)
            {
                // never seen — alert once
                if (AllowAlert(m.Id, now)) await PostAsync(m.Id, "never reported samples", null, ct);
                continue;
            }
            var age = now - anchor.Value;
            if (age >= _staleThreshold)
            {
                if (AllowAlert(m.Id, now))
                    await PostAsync(m.Id, $"no ingest in {(int)Math.Round(age.TotalMinutes)} minutes", (int)Math.Round(age.TotalMinutes), ct);
            }
            else
            {
                // recovered — reset per-machine cooldown
                _lastAlerted.Remove(m.Id);
            }
        }
    }

    private bool AllowAlert(string machineId, DateTime now)
    {
        if (_lastAlerted.TryGetValue(machineId, out var last) && (now - last) < _alertCoolDown)
            return false;
        _lastAlerted[machineId] = now;
        return true;
    }

    private async Task PostAsync(string machineId, string reason, int? staleMin, CancellationToken ct)
    {
        try
        {
            using var client = _http.CreateClient();
            var body = $"Machine '{machineId}': {reason}" + (staleMin is null ? "" : $" (stale={staleMin}m)");
            var url = $"{_baseUrl}/{_topic}";
            var msg = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "text/plain")
            };
            msg.Headers.TryAddWithoutValidation("Title", $"CNC {machineId} — OFFLINE");
            msg.Headers.TryAddWithoutValidation("Priority", "high");
            msg.Headers.TryAddWithoutValidation("Tags", "warning");
            var resp = await client.SendAsync(msg, ct);
            _logger.LogInformation("liveness alert posted for {Machine}: {Status}", machineId, resp.StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "failed to post liveness alert for {Machine}", machineId);
        }
    }
}
