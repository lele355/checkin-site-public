using CheckinApp.Data;
using CheckinApp.Models;
using CheckinApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CheckinApp.Pages.Health;

/// <summary>
/// 健康数据。绑定管理 + 六个指标（步数/睡眠/心率/血氧/压力/体重）。
/// <para>
/// `?kind=steps|sleep|hr|spo2|stress|weight` 进二级详情，与 App 端 HealthDetail 对齐（2026-11-27）。
/// 数据直读 SQLite：日表 HealthDaily / 小时表 HealthHourly（曲线）/ 体重表 HealthWeightLog（手填优先）。
/// </para>
/// </summary>
[Authorize(Policy = "perm:health.use")]
public class IndexModel(AppDbContext db, CurrentUser me, HealthSyncService sync, IHttpClientFactory httpFactory, IOptions<HealthOptions> opt) : PageModel
{
    private readonly AppDbContext _db = db;
    private readonly CurrentUser _me = me;
    private readonly HealthSyncService _sync = sync;
    private readonly IHttpClientFactory _httpFactory = httpFactory;
    private readonly HealthOptions _opt = opt.Value;

    private static readonly string[] Kinds = ["steps", "sleep", "hr", "spo2", "stress", "weight"];

    /// <summary>一天一行（同一天多个绑定合并后）</summary>
    public record DayRow(
        DateTime Date,
        int Steps, double Km, int Kcal, int ActMin,
        int SleepMin, string? SleepStart, string? SleepEnd,
        int Deep, int Light, int Rem, int Awake,
        double HrAvg, double HrMax, double HrMin, double HrResting,
        double Spo2Avg,
        double StressAvg, int Relaxed, int Mild, int Moderate, int Severe,
        double Weight);

    /// <summary>当日某小时的聚合点（画曲线用）</summary>
    public record HourRow(int Hour, double HrAvg, double HrMin, double HrMax, double Spo2Avg);

    public List<HealthBinding> Bindings { get; private set; } = [];
    /// <summary>近 14 天，按日期倒序（[0] 是今天）</summary>
    public List<DayRow> Days { get; private set; } = [];
    public DayRow? Today => Days.FirstOrDefault(d => d.Date == SiteClock.Today);
    /// <summary>当前二级详情，null = 主视图</summary>
    public string? Kind { get; private set; }
    /// <summary>详情页当天逐小时曲线</summary>
    public List<HourRow> Hours { get; private set; } = [];
    /// <summary>近 30 天体重（手填 + 设备），按日期升序</summary>
    public List<(DateTime Date, double Kg)> Weights { get; private set; } = [];

    public string? Note { get; private set; }
    public string? QrPng { get; private set; }
    public int QrBindingId { get; private set; }

    public async Task OnGetAsync(string? note, string? kind, CancellationToken ct)
    {
        Note = note;
        Kind = kind is not null && Kinds.Contains(kind) ? kind : null;
        await LoadAsync(ct);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        if (_me.UserId is not int uid) return;

        Bindings = await _db.HealthBindings.Where(b => b.UserId == uid).OrderBy(b => b.Id).ToListAsync(ct);

        var today = SiteClock.Today;
        var since = today.AddDays(-13);
        var rows = await _db.HealthDailies.AsNoTracking()
            .Where(d => d.UserId == uid && d.Date >= since)
            .ToListAsync(ct);

        // 手填体重优先（同一天有手填就盖掉设备值）
        var since30 = today.AddDays(-29);
        var logs = await _db.HealthWeightLogs.AsNoTracking()
            .Where(w => w.UserId == uid && w.Date >= since30)
            .OrderBy(w => w.Date).ToListAsync(ct);
        Weights = logs.GroupBy(w => w.Date.Date)
            .Select(g => (Date: g.Key, Kg: g.OrderByDescending(x => x.CreatedAt).First().WeightKg))
            .ToList();
        var manual = Weights.ToDictionary(w => w.Date, w => w.Kg);

        Days = rows.GroupBy(d => d.Date.Date)
            .Select(g =>
            {
                var firstSleep = g.FirstOrDefault(x => x.SleepStartAt is not null);
                var sleepEnd = g.FirstOrDefault(x => x.SleepEndAt is not null);
                var hrRows = g.Where(x => x.HrAvg > 0).ToList();
                var spRows = g.Where(x => x.Spo2Avg > 0).ToList();
                var stRows = g.Where(x => x.StressAvg > 0).ToList();
                var devWeight = g.Max(x => x.WeightKg);

                return new DayRow(
                    g.Key,
                    // 同一天多个绑定取「最大」而不是求和：多个设备测的是同一个人的步数，
                    // 求和会把 8234 步算成 16468（2026-11-27 实测：两个绑定的日数据完全相同）
                    g.Max(x => x.Steps),
                    Math.Round(g.Max(x => x.DistanceM) / 1000.0, 2),
                    (int)Math.Round(g.Max(x => x.CaloriesActive)),
                    g.Max(x => x.ActivityMinutes),
                    g.Max(x => x.SleepMinutes),
                    firstSleep?.SleepStartAt is { } ss ? SiteClock.ToLocal(ss).ToString("HH:mm") : null,
                    sleepEnd?.SleepEndAt is { } se ? SiteClock.ToLocal(se).ToString("HH:mm") : null,
                    g.Max(x => x.SleepDeepMin), g.Max(x => x.SleepLightMin),
                    g.Max(x => x.SleepRemMin), g.Max(x => x.SleepAwakeMin),
                    hrRows.Count > 0 ? Math.Round(hrRows.Average(x => x.HrAvg)) : 0,
                    hrRows.Count > 0 ? hrRows.Max(x => x.HrMax) : 0,
                    hrRows.Count > 0 ? hrRows.Where(x => x.HrMin > 0).Select(x => x.HrMin).DefaultIfEmpty(0).Min() : 0,
                    hrRows.Count > 0 ? Math.Round(hrRows.Average(x => x.HrResting)) : 0,
                    spRows.Count > 0 ? Math.Round(spRows.Average(x => x.Spo2Avg), 1) : 0,
                    stRows.Count > 0 ? Math.Round(stRows.Average(x => x.StressAvg)) : 0,
                    g.Max(x => x.StressRelaxedMin), g.Max(x => x.StressMildMin),
                    g.Max(x => x.StressModerateMin), g.Max(x => x.StressSevereMin),
                    manual.TryGetValue(g.Key, out var mw) ? mw : devWeight);
            })
            .OrderByDescending(d => d.Date)
            .ToList();

        if (Kind is "hr" or "spo2")
        {
            var hrs = await _db.HealthHourlies.AsNoTracking()
                .Where(h => h.UserId == uid && h.Date == today)
                .ToListAsync(ct);
            Hours = hrs.GroupBy(h => h.Hour)
                .Select(g => new HourRow(
                    g.Key,
                    Math.Round(g.Average(x => x.HrAvg)),
                    Math.Round(g.Where(x => x.HrMin > 0).Select(x => x.HrMin).DefaultIfEmpty(0).Min()),
                    Math.Round(g.Max(x => x.HrMax)),
                    Math.Round(g.Average(x => x.Spo2Avg), 1)))
                .OrderBy(h => h.Hour).ToList();
        }
    }

    /// <summary>手填今日体重（同天覆盖）</summary>
    public async Task<IActionResult> OnPostWeightAsync(double kg, CancellationToken ct)
    {
        if (_me.UserId is not int uid) return RedirectToPage();
        if (kg is < 20 or > 300) return RedirectToPage("Index", new { kind = "weight", note = "体重要在 20~300 kg 之间" });

        var today = SiteClock.Today;
        var row = await _db.HealthWeightLogs
            .FirstOrDefaultAsync(w => w.UserId == uid && w.Date == today, ct);
        if (row is null)
        {
            _db.HealthWeightLogs.Add(new HealthWeightLog { UserId = uid, Date = today, WeightKg = kg, CreatedAt = DateTime.UtcNow });
        }
        else
        {
            row.WeightKg = kg;
            row.CreatedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return RedirectToPage("Index", new { kind = "weight", note = "已记录" });
    }

    public async Task<IActionResult> OnPostSyncAsync(CancellationToken ct)
    {
        if (_me.UserId is not int uid) return RedirectToPage();
        var results = await _sync.SyncAllAsync(uid, forceLookback: true, ct);
        var okCount = results.Count;
        return RedirectToPage(new { note = $"已同步 {okCount} 个绑定" });
    }

    /// <summary>发起 QR 绑定（调 bridge，复用 API 同款链路）</summary>
    public async Task<IActionResult> OnPostStartBindAsync(CancellationToken ct)
    {
        if (_me.UserId is not int uid) return RedirectToPage();
        var http = _httpFactory.CreateClient("health-bridge");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_opt.BridgeBaseUrl.TrimEnd('/')}/api/bindings/qr/start");
        if (_opt.BridgeToken.Length > 0) req.Headers.Authorization = new("Bearer", _opt.BridgeToken);
        using var resp = await http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return RedirectToPage(new { note = "二维码服务暂不可用" });
        using var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var d = doc.RootElement;
        var binding = new HealthBinding
        {
            UserId = uid,
            BridgeBindingKey = d.GetProperty("binding_id").GetString() ?? "",
            DisplayName = "新的绑定",
            Status = "pending",
        };
        _db.HealthBindings.Add(binding);
        await _db.SaveChangesAsync(ct);

        QrPng = d.GetProperty("qr_png").GetString();
        QrBindingId = binding.Id;
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostUnbindAsync(int id, CancellationToken ct)
    {
        if (_me.UserId is not int uid) return RedirectToPage();
        var b = await _db.HealthBindings.FirstOrDefaultAsync(x => x.Id == id && x.UserId == uid, ct);
        if (b is null) return RedirectToPage();
        _db.HealthBindings.Remove(b);
        await _db.SaveChangesAsync(ct);
        try
        {
            var http = _httpFactory.CreateClient("health-bridge");
            using var req = new HttpRequestMessage(HttpMethod.Delete,
                $"{_opt.BridgeBaseUrl.TrimEnd('/')}/api/bindings/{Uri.EscapeDataString(b.BridgeBindingKey)}");
            if (_opt.BridgeToken.Length > 0) req.Headers.Authorization = new("Bearer", _opt.BridgeToken);
            await http.SendAsync(req, ct);
        }
        catch { /* bridge 不可达也先把本地删干净 */ }
        return RedirectToPage(new { note = "已解绑" });
    }
}
