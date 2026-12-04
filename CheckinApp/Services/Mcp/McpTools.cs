using CheckinApp.Api;
using CheckinApp.Data;
using CheckinApp.Models;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace CheckinApp.Services.Mcp;

/// <summary>工具调用上下文：uid 已按「Key 主人 / 管理员模拟」解析好，handler 只管数据。</summary>
public sealed record McpCall(int Uid, JsonElement Args);

/// <summary>工具执行错误（业务层）：tools/call 以 isError 结果返回给 AI，不升级成协议错误。</summary>
public sealed class McpToolException(string message) : Exception(message);

/// <summary>单个 MCP 工具的登记项。</summary>
public sealed record McpToolDef(
    string Name,
    string Description,
    Dictionary<string, object> InputSchema,
    string Perm,
    bool Write,
    bool AdminOnly,
    Func<AppDbContext, McpCall, object> Handler);

/// <summary>
/// MCP 工具目录 —— 单文件登记式（2026-11-27）。
///
/// 【扩展性约定】新增/修改数据模块时，本目录与 AiActions/AiPrompt（站内 AI 助手工具）
/// 必须同步更新 —— 两处都是对外数据面，漏更新 = 外部 AI 读不到/写不了新数据。
/// （SOP 铁律 0.4「数据面双清单同步」）
///
/// 【授权约定】每个工具声明所需权限码 Perm：
///   有效 = Key 数据范围 ∩ 用户角色权限（角色面在 PermissionAuth 裁决不在此处重复），
///   写工具另需 readwrite；AdminOnly 工具仅管理员 Key 可见可用。
/// </summary>
public static class McpToolCatalog
{
    public static readonly IReadOnlyList<McpToolDef> All = Build();

    // 注：不要给 FirstOrDefault 传第二个 null 默认值 —— 那会让 TSource 被推断成 McpToolDef?，
    //     lambda 参数 t 随之变可空、t.Name 报 CS8602（运行时无害，纯可空注解噪音）。单参重载本就返回 McpToolDef?。
    public static McpToolDef? Find(string name) => All.FirstOrDefault(t => t.Name == name);

    // ---------- 参数取值 ----------
    private static string Str(JsonElement a, string n, string def = "") =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
            ? (v.GetString() ?? def) : def;

    private static int? Int(JsonElement a, string n) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(n, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

    private static decimal Dec(JsonElement a, string n, decimal def = 0) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(n, out var v)
        && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : def;

    private static bool Flag(JsonElement a, string n) =>
        a.ValueKind == JsonValueKind.Object && a.TryGetProperty(n, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() == "true"));

    private static DateTime Day(string? s) =>
        ApiKit.ParseDate(s) ?? throw new McpToolException("日期格式应为 yyyy-MM-dd");

    private static DateTime DayOr(string? s, DateTime fallback) => ApiKit.ParseDate(s) ?? fallback;

    /// <summary>月份参数（yyyy-MM）→ 当月起止；缺省 = 本月。</summary>
    private static (DateTime From, DateTime To) MonthRange(string? month)
    {
        var today = DateTime.Today;
        if (string.IsNullOrWhiteSpace(month)) return (new DateTime(today.Year, today.Month, 1), today.AddDays(1));
        if (!DateTime.TryParseExact(month + "-01", "yyyy-MM-dd", null,
            System.Globalization.DateTimeStyles.None, out var first))
            throw new McpToolException("月份格式应为 yyyy-MM");
        return (first, first.AddMonths(1));
    }

    /// <summary>
    /// 情侣域成员 Uid —— 带调用者身份校验。
    ///
    /// 【2026-12-04 中期整理修】原来这个函数只回答「谁是情侣角色」，
    /// 不回答「调用者你是不是那两个人」，于是 get_moods / get_poop_log /
    /// get_couple_questions / get_period_records 四个工具对任何持有对应权限码的
    /// 非成员都返回情侣双方的全部数据（经期是全站最敏感的一类）。
    /// 情侣空间的设计口径是「仅限指定两人，管理员不混入」，所以在入口统一把关：
    /// 调用者不在成员集合里就直接拒绝 —— 一处改动覆盖全部四个工具。
    /// </summary>
    private static List<int> CoupleUids(AppDbContext db, int uid)
    {
        var members = db.Users
            .Where(u => u.IsActive && u.Role != null && u.Role.Name == "情侣")
            .Select(u => u.Id).ToList();
        if (!members.Contains(uid))
            throw new McpToolException("仅情侣双方可用");
        return members;
    }

    // ---------- JSON Schema 积木 ----------
    private static Dictionary<string, object> P(string type, string desc) => new()
    {
        ["type"] = type, ["description"] = desc,
    };

    private static Dictionary<string, object> Props(params (string Key, Dictionary<string, object> Val)[] items)
        => items.ToDictionary(i => i.Key, i => (object)i.Val);

    private static Dictionary<string, object> Schema(Dictionary<string, object> props, params string[] required) => new()
    {
        ["type"] = "object",
        ["properties"] = props,
        ["required"] = required,
    };

    private static McpToolDef Tool(
        string name, string desc, Dictionary<string, object> schema, string perm,
        Func<AppDbContext, McpCall, object> handler, bool write = false, bool adminOnly = false)
        => new(name, desc, schema, perm, write, adminOnly, handler);

    // ==================== 目录 ====================
    private static List<McpToolDef> Build() =>
    [
        // ---------- 工作台 / 提醒 ----------
        Tool("get_dashboard", "工作台今日概览：今日日程、未完成备忘、习惯打卡状态、最近纪念日",
            Schema(new()), "workbench.view", (db, c) =>
            {
                var today = DateTime.Today;
                var schedules = db.Schedules
                    .Where(s => s.UserId == c.Uid && s.StartAt >= today && s.StartAt < today.AddDays(1))
                    .OrderBy(s => s.StartAt).Take(20).ToList()
                    .Select(s => new { id = s.Id, title = s.Title, startAt = ApiKit.T(s.StartAt), allDay = s.AllDay });
                var memos = db.Memos
                    .Where(m => m.UserId == c.Uid && !m.Done)
                    .OrderByDescending(m => m.Pinned).ThenByDescending(m => m.UpdatedAt)
                    .Take(10).ToList()
                    .Select(m => new { id = m.Id, title = m.Title });
                var habits = db.Habits.Where(h => h.UserId == c.Uid).ToList();
                var doneToday = db.HabitCheckins
                    .Count(x => x.UserId == c.Uid && x.CheckinDate == today);
                var next = db.Anniversaries.Where(a => a.UserId == c.Uid).ToList()
                    .Select(a => new { a.Title, date = ApiKit.D(a.Date), a.RepeatYearly })
                    .FirstOrDefault();
                return new { today = ApiKit.D(today), schedules, memos, habits = new { total = habits.Count, checkedToday = doneToday }, nextAnniversary = next };
            }),

        Tool("get_reminders", "近期提醒：未来 7 天的日程与纪念日倒计时",
            Schema(new()), "reminders.use", (db, c) =>
            {
                var today = DateTime.Today;
                var schedules = db.Schedules
                    .Where(s => s.UserId == c.Uid && s.StartAt >= today && s.StartAt < today.AddDays(7))
                    .OrderBy(s => s.StartAt).Take(50).ToList()
                    .Select(s => new { id = s.Id, title = s.Title, startAt = ApiKit.T(s.StartAt) });
                var annivs = db.Anniversaries.Where(a => a.UserId == c.Uid).ToList()
                    .Select(a =>
                    {
                        var next = a.RepeatYearly
                            ? new DateTime(today.Year, a.Date.Month, a.Date.Day) < today
                                ? new DateTime(today.Year + 1, a.Date.Month, a.Date.Day)
                                : new DateTime(today.Year, a.Date.Month, a.Date.Day)
                            : a.Date.Date;
                        return new { id = a.Id, title = a.Title, daysLeft = (int)(next - today).TotalDays, date = ApiKit.D(a.Date) };
                    }).Where(x => x.daysLeft <= 30).OrderBy(x => x.daysLeft);
                return new { schedules, anniversaries = annivs };
            }),

        // ---------- 日程 ----------
        Tool("get_schedules", "查询日程（默认近 1 月到未来 2 月），可按日期范围过滤",
            Schema(Props(("from", P("string", "开始日期 yyyy-MM-dd，缺省=1 个月前")), ("to", P("string", "结束日期 yyyy-MM-dd，缺省=2 个月后")))),
            "schedule.use", (db, c) =>
            {
                var from = DayOr(Str(c.Args, "from"), DateTime.Today.AddMonths(-1));
                var to = DayOr(Str(c.Args, "to"), DateTime.Today.AddMonths(2));
                var items = db.Schedules
                    .Where(s => s.UserId == c.Uid && s.StartAt >= from && s.StartAt <= to)
                    .OrderBy(s => s.StartAt).Take(500).ToList()
                    .Select(s => new
                    {
                        id = s.Id, title = s.Title, description = s.Description,
                        startAt = ApiKit.T(s.StartAt), endAt = ApiKit.TN(s.EndAt), allDay = s.AllDay,
                    });
                return new { items, from = ApiKit.D(from), to = ApiKit.D(to) };
            }),

        Tool("add_schedule", "新建日程",
            Schema(Props(
                ("title", P("string", "标题（必填，≤100 字）")),
                ("startAt", P("string", "开始时间 yyyy-MM-dd 或 yyyy-MM-ddTHH:mm（必填）")),
                ("endAt", P("string", "结束时间，可空")),
                ("allDay", P("boolean", "是否全天，默认 false")),
                ("description", P("string", "备注，≤2000 字"))), "title", "startAt"),
            "schedule.use", (db, c) =>
            {
                var start = ApiKit.ParseDT(Str(c.Args, "startAt")) ?? throw new McpToolException("请选择开始时间");
                var end = ApiKit.ParseDT(Str(c.Args, "endAt"));
                if (end is not null && end < start) throw new McpToolException("结束时间不能早于开始时间");
                var item = new ScheduleItem
                {
                    UserId = c.Uid,
                    Title = ApiKit.Req(Str(c.Args, "title"), "标题", 100),
                    Description = ApiKit.Cut(Str(c.Args, "description"), 2000),
                    StartAt = start, EndAt = end, AllDay = Flag(c.Args, "allDay"),
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                db.Schedules.Add(item);
                db.SaveChanges();
                return new { id = item.Id };
            }, write: true),

        Tool("delete_schedule", "删除日程（只能删自己的）",
            Schema(Props(("id", P("integer", "日程 id（必填）"))), "id"),
            "schedule.use", (db, c) =>
            {
                var id = Int(c.Args, "id") ?? throw new McpToolException("缺少 id");
                var item = db.Schedules.FirstOrDefault(s => s.Id == id && s.UserId == c.Uid)
                           ?? throw new McpToolException("日程不存在或已删除");
                db.Schedules.Remove(item);
                db.SaveChanges();
                return new { deleted = id };
            }, write: true),

        // ---------- 备忘 ----------
        Tool("get_memos", "查询备忘便签（可按关键词搜标题/内容）",
            Schema(Props(("q", P("string", "搜索关键词，可空")))),
            "memo.use", (db, c) =>
            {
                var q = Str(c.Args, "q").Trim();
                var rows = db.Memos.Where(m => m.UserId == c.Uid);
                if (q.Length > 0) rows = rows.Where(m => m.Title.Contains(q) || m.Content.Contains(q));
                var items = rows.OrderByDescending(m => m.Pinned).ThenByDescending(m => m.UpdatedAt)
                    .Take(300).ToList()
                    .Select(m => new
                    {
                        id = m.Id, title = m.Title, content = m.Content,
                        pinned = m.Pinned, done = m.Done,
                        updatedAt = ApiKit.StampUtc(m.UpdatedAt),
                    });
                return new { items };
            }),

        Tool("add_memo", "新建备忘便签",
            Schema(Props(
                ("title", P("string", "标题（必填，≤100 字）")),
                ("content", P("string", "正文，≤5000 字")),
                ("pinned", P("boolean", "是否置顶"))), "title"),
            "memo.use", (db, c) =>
            {
                var m = new MemoItem
                {
                    UserId = c.Uid,
                    Title = ApiKit.Req(Str(c.Args, "title"), "标题", 100),
                    Content = ApiKit.Cut(Str(c.Args, "content"), 5000),
                    Pinned = Flag(c.Args, "pinned"),
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                db.Memos.Add(m);
                db.SaveChanges();
                return new { id = m.Id };
            }, write: true),

        Tool("delete_memo", "删除备忘便签（只能删自己的）",
            Schema(Props(("id", P("integer", "备忘 id（必填）"))), "id"),
            "memo.use", (db, c) =>
            {
                var id = Int(c.Args, "id") ?? throw new McpToolException("缺少 id");
                var m = db.Memos.FirstOrDefault(x => x.Id == id && x.UserId == c.Uid)
                        ?? throw new McpToolException("备忘不存在或已删除");
                db.Memos.Remove(m);
                db.SaveChanges();
                return new { deleted = id };
            }, write: true),

        // ---------- 习惯打卡 ----------
        Tool("get_habits", "习惯打卡列表：每个习惯的今日状态与近 30 天打卡日",
            Schema(new()), "habits.use", (db, c) =>
            {
                var today = DateTime.Today;
                var since = today.AddDays(-30);
                var habits = db.Habits.Where(h => h.UserId == c.Uid).OrderBy(h => h.Id).ToList();
                var checks = db.HabitCheckins
                    .Where(x => x.UserId == c.Uid && x.CheckinDate >= since)
                    .ToList();
                var items = habits.Select(h => new
                {
                    id = h.Id, name = h.Name, icon = h.Icon,
                    todayChecked = checks.Any(x => x.HabitId == h.Id && x.CheckinDate == today),
                    recent = checks.Where(x => x.HabitId == h.Id)
                        .OrderByDescending(x => x.CheckinDate).Take(10)
                        .Select(x => ApiKit.D(x.CheckinDate)).ToList(),
                });
                return new { items };
            }),

        Tool("add_habit", "新建习惯（打卡目标）",
            Schema(Props(
                ("name", P("string", "习惯名（必填，≤30 字）")),
                ("icon", P("string", "单个 emoji 图标，可空"))), "name"),
            "habits.use", (db, c) =>
            {
                var h = new Habit
                {
                    UserId = c.Uid,
                    Name = ApiKit.Req(Str(c.Args, "name"), "习惯名", 30),
                    Icon = ApiKit.Cut(Str(c.Args, "icon"), 4) is { Length: > 0 } ic ? ic : "🌱",
                    CreatedAt = DateTime.UtcNow,
                };
                db.Habits.Add(h);
                db.SaveChanges();
                return new { id = h.Id };
            }, write: true),

        Tool("checkin_habit", "给习惯打卡（默认今天；同一天重复打卡会被忽略）",
            Schema(Props(
                ("id", P("integer", "习惯 id（必填）")),
                ("date", P("string", "打卡日期 yyyy-MM-dd，缺省=今天")),
                ("note", P("string", "打卡备注"))), "id"),
            "habits.use", (db, c) =>
            {
                var id = Int(c.Args, "id") ?? throw new McpToolException("缺少 id");
                var habit = db.Habits.FirstOrDefault(h => h.Id == id && h.UserId == c.Uid)
                            ?? throw new McpToolException("习惯不存在");
                var day = DayOr(Str(c.Args, "date"), DateTime.Today);
                if (db.HabitCheckins.Any(x => x.HabitId == id && x.CheckinDate == day))
                    return new { id, date = ApiKit.D(day), skipped = true };
                var row = new HabitCheckin
                {
                    HabitId = id, UserId = c.Uid, CheckinDate = day,
                    Note = ApiKit.Cut(Str(c.Args, "note"), 200),
                    CreatedAt = DateTime.UtcNow,
                };
                db.HabitCheckins.Add(row);
                db.SaveChanges();
                return new { id = row.Id, habitId = id, date = ApiKit.D(day) };
            }, write: true),

        // ---------- 记账 ----------
        Tool("get_expenses", "查询记账流水（默认当月，可按日期范围）",
            Schema(Props(
                ("from", P("string", "开始日期 yyyy-MM-dd，缺省=当月 1 号")),
                ("to", P("string", "结束日期 yyyy-MM-dd，缺省=今天")))),
            "expense.use", (db, c) =>
            {
                var (mFrom, mTo) = MonthRange(null);
                var from = DayOr(Str(c.Args, "from"), mFrom);
                var to = DayOr(Str(c.Args, "to"), DateTime.Today);
                var items = db.Expenses
                    .Where(e => e.UserId == c.Uid && e.OccurDate >= from && e.OccurDate <= to)
                    .OrderByDescending(e => e.OccurDate).Take(200).ToList()
                    .Select(e => new
                    {
                        id = e.Id, amount = e.Amount, type = e.Type, category = e.Category,
                        occurDate = ApiKit.D(e.OccurDate), note = e.Note,
                    });
                return new { items, from = ApiKit.D(from), to = ApiKit.D(to) };
            }),

        Tool("get_expense_summary", "记账月度汇总：收入/支出/分类合计（默认当月）",
            Schema(Props(("month", P("string", "月份 yyyy-MM，缺省=当月")))),
            "expense.use", (db, c) =>
            {
                var (from, to) = MonthRange(Str(c.Args, "month"));
                var rows = db.Expenses
                    .Where(e => e.UserId == c.Uid && e.OccurDate >= from && e.OccurDate < to)
                    .ToList();
                return new
                {
                    month = from.ToString("yyyy-MM"),
                    income = rows.Where(e => e.Type == "in").Sum(e => e.Amount),
                    expense = rows.Where(e => e.Type != "in").Sum(e => e.Amount),
                    byCategory = rows.Where(e => e.Type != "in")
                        .GroupBy(e => e.Category)
                        .Select(g => new { category = g.Key, total = g.Sum(x => x.Amount) })
                        .OrderByDescending(x => x.total).ToList(),
                };
            }),

        Tool("get_expense_categories", "记账分类列表（新建流水前先查可用分类）",
            Schema(new()), "expense.use", (db, c) =>
            {
                var u = db.Users.Find(c.Uid);
                return new { categories = ExpenseCategoryCatalog.Load(u?.ExpenseCategories) };
            }),

        Tool("add_expense", "记一笔账",
            Schema(Props(
                ("amount", P("number", "金额（正数，必填）")),
                ("type", P("string", "out=支出（默认）/ in=收入")),
                ("category", P("string", "分类，如 餐饮/交通/学习；缺省=其他")),
                ("occurDate", P("string", "发生日期 yyyy-MM-dd，缺省=今天")),
                ("note", P("string", "备注"))), "amount"),
            "expense.use", (db, c) =>
            {
                var amount = Dec(c.Args, "amount");
                if (amount <= 0) throw new McpToolException("金额必须大于 0");
                var e = new ExpenseItem
                {
                    UserId = c.Uid,
                    Amount = amount,
                    Type = Str(c.Args, "type") == "in" ? "in" : "out",
                    Category = ApiKit.Cut(Str(c.Args, "category"), 20) is { Length: > 0 } cat ? cat : "其他",
                    OccurDate = DayOr(Str(c.Args, "occurDate"), DateTime.Today),
                    Note = ApiKit.Cut(Str(c.Args, "note"), 200),
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                db.Expenses.Add(e);
                db.SaveChanges();
                return new { id = e.Id };
            }, write: true),

        Tool("delete_expense", "删一笔账（只能删自己的）",
            Schema(Props(("id", P("integer", "流水 id（必填）"))), "id"),
            "expense.use", (db, c) =>
            {
                var id = Int(c.Args, "id") ?? throw new McpToolException("缺少 id");
                var e = db.Expenses.FirstOrDefault(x => x.Id == id && x.UserId == c.Uid)
                        ?? throw new McpToolException("流水不存在或已删除");
                db.Expenses.Remove(e);
                db.SaveChanges();
                return new { deleted = id };
            }, write: true),

        // ---------- 课程表 ----------
        Tool("get_courses", "当前学期课表：按周几/大节排列的课程清单",
            Schema(new()), "courses.use", (db, c) =>
            {
                var sem = db.Semesters.FirstOrDefault(s => s.UserId == c.Uid && s.IsCurrent)
                          ?? db.Semesters.Where(s => s.UserId == c.Uid).OrderByDescending(s => s.Id).FirstOrDefault();
                var rows = db.Courses.Where(x => x.UserId == c.Uid && (sem == null || x.SemesterId == sem.Id))
                    .OrderBy(x => x.Weekday).ThenBy(x => x.StartPeriod).ToList()
                    .Select(x => new
                    {
                        id = x.Id, name = x.Name, teacher = x.Teacher, location = x.Location,
                        weekday = x.Weekday, startPeriod = x.StartPeriod, endPeriod = x.EndPeriod,
                        weeks = x.WeeksText, category = x.Category,
                    });
                return new { semester = sem?.Name ?? "(未设置)", items = rows };
            }),

        // ---------- 纪念日 ----------
        Tool("get_anniversaries", "纪念日列表（含倒计时）",
            Schema(new()), "anniversary.use", (db, c) =>
            {
                var today = DateTime.Today;
                var items = db.Anniversaries.Where(a => a.UserId == c.Uid).ToList()
                    .Select(a =>
                    {
                        var next = a.RepeatYearly
                            ? new DateTime(today.Year, a.Date.Month, a.Date.Day) < today
                                ? new DateTime(today.Year + 1, a.Date.Month, a.Date.Day)
                                : new DateTime(today.Year, a.Date.Month, a.Date.Day)
                            : a.Date.Date;
                        return new
                        {
                            id = a.Id, title = a.Title, date = ApiKit.D(a.Date),
                            repeatYearly = a.RepeatYearly, note = a.Note,
                            daysLeft = (int)(next - today).TotalDays,
                        };
                    }).OrderBy(x => x.daysLeft);
                return new { items };
            }),

        Tool("add_anniversary", "新建纪念日",
            Schema(Props(
                ("title", P("string", "标题（必填，≤50 字）")),
                ("date", P("string", "日期 yyyy-MM-dd（必填）")),
                ("repeatYearly", P("boolean", "是否每年重复，默认 true")),
                ("note", P("string", "备注"))), "title", "date"),
            "anniversary.use", (db, c) =>
            {
                var a = new AnniversaryItem
                {
                    UserId = c.Uid,
                    Title = ApiKit.Req(Str(c.Args, "title"), "标题", 50),
                    Date = Day(Str(c.Args, "date")),
                    RepeatYearly = !c.Args.TryGetProperty("repeatYearly", out _) || Flag(c.Args, "repeatYearly"),
                    Note = ApiKit.Cut(Str(c.Args, "note"), 200),
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                db.Anniversaries.Add(a);
                db.SaveChanges();
                return new { id = a.Id };
            }, write: true),

        Tool("delete_anniversary", "删除纪念日（只能删自己的）",
            Schema(Props(("id", P("integer", "纪念日 id（必填）"))), "id"),
            "anniversary.use", (db, c) =>
            {
                var id = Int(c.Args, "id") ?? throw new McpToolException("缺少 id");
                var a = db.Anniversaries.FirstOrDefault(x => x.Id == id && x.UserId == c.Uid)
                        ?? throw new McpToolException("纪念日不存在或已删除");
                db.Anniversaries.Remove(a);
                db.SaveChanges();
                return new { deleted = id };
            }, write: true),

        // ---------- 留言板 ----------
        Tool("get_board_messages", "留言板最新留言",
            Schema(Props(("limit", P("integer", "条数，默认 20")))),
            "board.use", (db, c) =>
            {
                var limit = Math.Clamp(Int(c.Args, "limit") ?? 20, 1, 100);
                var items = db.BoardMessages.Include(b => b.User)
                    .OrderByDescending(b => b.CreatedAt).Take(limit).ToList()
                    .Select(b => new
                    {
                        id = b.Id, user = b.User?.DisplayName ?? "?",
                        content = b.Content, createdAt = ApiKit.StampUtc(b.CreatedAt),
                    });
                return new { items };
            }),

        Tool("post_board_message", "在留言板发一条留言",
            Schema(Props(("content", P("string", "留言内容（必填，≤1000 字）"))), "content"),
            "board.use", (db, c) =>
            {
                var m = new BoardMessage
                {
                    UserId = c.Uid,
                    Content = ApiKit.Req(Str(c.Args, "content"), "留言", 1000),
                    CreatedAt = DateTime.UtcNow,
                };
                db.BoardMessages.Add(m);
                db.SaveChanges();
                return new { id = m.Id };
            }, write: true),

        // ---------- 情侣空间（敏感域，勾选范围后才可用） ----------
        Tool("get_moods", "情侣双方心情记录（默认当月；互见：双方数据都能看）",
            Schema(Props(("month", P("string", "月份 yyyy-MM，缺省=当月")))),
            "couples.view", (db, c) =>
            {
                var (from, to) = MonthRange(Str(c.Args, "month"));
                var members = CoupleUids(db, c.Uid);
                var items = db.MoodLogs.Include(m => m.User)
                    .Where(m => members.Contains(m.UserId) && m.Date >= from && m.Date < to)
                    .OrderBy(m => m.Date).ToList()
                    .Select(m => new
                    {
                        user = m.User?.DisplayName ?? "?", date = ApiKit.D(m.Date),
                        mood = m.Mood, note = m.Note,
                    });
                return new { items };
            }),

        Tool("add_mood", "记一条心情（记在自己名下；1 开心 / 2 平淡 / 3 难过 / 4 生气 / 5 困 / 6 害羞）",
            Schema(Props(
                ("mood", P("integer", "心情档 1..6（必填）")),
                ("date", P("string", "日期 yyyy-MM-dd，缺省=今天")),
                ("note", P("string", "备注"))), "mood"),
            "couples.view", (db, c) =>
            {
                var mood = Int(c.Args, "mood") ?? 0;
                if (mood is < 1 or > 6) throw new McpToolException("mood 必须是 1..6");
                var day = DayOr(Str(c.Args, "date"), DateTime.Today);
                var row = db.MoodLogs.FirstOrDefault(m => m.UserId == c.Uid && m.Date == day);
                if (row is null)
                {
                    row = new MoodLog { UserId = c.Uid, Date = day };
                    db.MoodLogs.Add(row);
                }
                row.Mood = mood;
                row.Note = ApiKit.Cut(Str(c.Args, "note"), 200);
                row.UpdatedAt = DateTime.UtcNow;
                db.SaveChanges();
                return new { date = ApiKit.D(day), mood };
            }, write: true),

        Tool("get_poop_log", "情侣双方排便打卡记录（默认当月；互见）",
            Schema(Props(("month", P("string", "月份 yyyy-MM，缺省=当月")))),
            "couples.view", (db, c) =>
            {
                var (from, to) = MonthRange(Str(c.Args, "month"));
                var members = CoupleUids(db, c.Uid);
                var items = db.PoopLogs.Include(p => p.User)
                    .Where(p => members.Contains(p.UserId) && p.At >= from && p.At < to)
                    .OrderByDescending(p => p.At).Take(100).ToList()
                    .Select(p => new { user = p.User?.DisplayName ?? "?", at = ApiKit.T(p.At), note = p.Note });
                return new { items };
            }),

        Tool("get_couple_questions", "情侣互相提问列表（可按状态过滤：open=待答 / answered=已答）",
            Schema(Props(("status", P("string", "open / answered，缺省=全部")))),
            "couples.view", (db, c) =>
            {
                var members = CoupleUids(db, c.Uid);
                var rows = db.CoupleQuestions.Include(q => q.FromUser).Include(q => q.ToUser)
                    .Where(q => members.Contains(q.FromUserId));
                var status = Str(c.Args, "status");
                if (status == "open") rows = rows.Where(q => q.AnsweredAt == null);
                else if (status == "answered") rows = rows.Where(q => q.AnsweredAt != null);
                var items = rows.OrderByDescending(q => q.Id).Take(50).ToList()
                    .Select(q => new
                    {
                        id = q.Id, from = q.FromUser?.DisplayName ?? "?", to = q.ToUser?.DisplayName ?? "?",
                        question = q.Content,
                        answer = q.Answer, answered = q.AnsweredAt != null,
                    });
                return new { items };
            }),

        Tool("get_couple_summaries", "情侣 AI 月度总结列表（最近若干条）",
            Schema(Props(("limit", P("integer", "条数，默认 6")))),
            "couples.view", (db, c) =>
            {
                var limit = Math.Clamp(Int(c.Args, "limit") ?? 6, 1, 24);
                var items = db.CoupleMonthlySummaries
                    .OrderByDescending(s => s.Month).Take(limit).ToList()
                    .Select(s => new { month = ApiKit.D(s.Month), content = s.Content, isFinal = s.IsFinal });
                return new { items };
            }),

        // ---------- 经期（敏感域） ----------
        Tool("get_period_records", "经期记录（默认近 90 天；情侣互见）",
            Schema(Props(("from", P("string", "开始日期 yyyy-MM-dd，缺省=90 天前")))),
            "period.use", (db, c) =>
            {
                var from = DayOr(Str(c.Args, "from"), DateTime.Today.AddDays(-90));
                var members = CoupleUids(db, c.Uid);
                var items = db.PeriodRecords.Include(p => p.User)
                    .Where(p => members.Contains(p.UserId) && p.StartDate >= from)
                    .OrderByDescending(p => p.StartDate).Take(60).ToList()
                    .Select(p => new
                    {
                        user = p.User?.DisplayName ?? "?",
                        startDate = ApiKit.D(p.StartDate), endDate = ApiKit.DN(p.EndDate), note = p.Note,
                    });
                return new { items };
            }),

        // ---------- 健康（敏感域） ----------
        Tool("get_health_daily", "健康日汇总：步数/睡眠/心率/血氧（默认近 14 天，最多 31 天）",
            Schema(Props(
                ("from", P("string", "开始日期 yyyy-MM-dd，缺省=14 天前")),
                ("to", P("string", "结束日期 yyyy-MM-dd，缺省=今天")))),
            "health.use", (db, c) =>
            {
                var from = DayOr(Str(c.Args, "from"), DateTime.Today.AddDays(-14));
                var to = DayOr(Str(c.Args, "to"), DateTime.Today);
                var items = db.HealthDailies
                    .Where(h => h.UserId == c.Uid && h.Date >= from && h.Date <= to)
                    .OrderByDescending(h => h.Date).Take(31).ToList()
                    .Select(h => new
                    {
                        date = ApiKit.D(h.Date), steps = h.Steps, distanceM = h.DistanceM,
                        caloriesTotal = h.CaloriesTotal, hrAvg = h.HrAvg, spo2Avg = h.Spo2Avg,
                        sleepMinutes = h.SleepMinutes, sleepScore = h.SleepScore,
                    });
                return new { items };
            }),

        Tool("get_health_weight", "体重记录（手填+设备，默认近 90 天）",
            Schema(Props(("from", P("string", "开始日期 yyyy-MM-dd，缺省=90 天前")))),
            "health.use", (db, c) =>
            {
                var from = DayOr(Str(c.Args, "from"), DateTime.Today.AddDays(-90));
                var items = db.HealthWeightLogs
                    .Where(w => w.UserId == c.Uid && w.Date >= from)
                    .OrderByDescending(w => w.Date).Take(100).ToList()
                    .Select(w => new { date = ApiKit.D(w.Date), weightKg = w.WeightKg });
                return new { items };
            }),

        Tool("add_health_weight", "手填体重（同一天重复填写会覆盖）",
            Schema(Props(
                ("weightKg", P("number", "体重 kg（必填，20~300）")),
                ("date", P("string", "日期 yyyy-MM-dd，缺省=今天"))), "weightKg"),
            "health.use", (db, c) =>
            {
                var kg = (double)Dec(c.Args, "weightKg");
                if (kg is < 20 or > 300) throw new McpToolException("体重应在 20~300kg 之间");
                var day = DayOr(Str(c.Args, "date"), DateTime.Today);
                var row = db.HealthWeightLogs.FirstOrDefault(w => w.UserId == c.Uid && w.Date == day);
                if (row is null)
                {
                    row = new HealthWeightLog { UserId = c.Uid, Date = day };
                    db.HealthWeightLogs.Add(row);
                }
                row.WeightKg = kg;
                db.SaveChanges();
                return new { date = ApiKit.D(day), weightKg = kg };
            }, write: true),

        // ---------- 统计 ----------
        Tool("get_stats_overview", "生活统计概览：本月收支、近 30 天打卡、各项数据量",
            Schema(new()), "stats.use", (db, c) =>
            {
                var today = DateTime.Today;
                var mFrom = new DateTime(today.Year, today.Month, 1);
                var expenses = db.Expenses.Where(e => e.UserId == c.Uid && e.OccurDate >= mFrom).ToList();
                var since = today.AddDays(-30);
                return new
                {
                    month = mFrom.ToString("yyyy-MM"),
                    expense = new
                    {
                        income = expenses.Where(e => e.Type == "in").Sum(e => e.Amount),
                        spend = expenses.Where(e => e.Type != "in").Sum(e => e.Amount),
                    },
                    habits = new
                    {
                        total = db.Habits.Count(h => h.UserId == c.Uid),
                        checkins30d = db.HabitCheckins.Count(x => x.UserId == c.Uid && x.CheckinDate >= since),
                    },
                    counts = new
                    {
                        schedules = db.Schedules.Count(s => s.UserId == c.Uid),
                        memos = db.Memos.Count(m => m.UserId == c.Uid),
                        anniversaries = db.Anniversaries.Count(a => a.UserId == c.Uid),
                        expenses = db.Expenses.Count(e => e.UserId == c.Uid),
                    },
                };
            }),

        // ---------- 管理员通道（仅管理员 Key） ----------
        Tool("admin_list_users", "管理员：全部用户名单（配合其他工具的 user_id 参数做跨用户读写）",
            Schema(new()), "admin.data", (db, c) =>
            {
                var items = db.Users.Include(u => u.Role).OrderBy(u => u.Id).ToList()
                    .Select(u => new
                    {
                        id = u.Id, username = u.Username, displayName = u.DisplayName,
                        role = u.Role?.Name ?? "-", active = u.IsActive,
                    });
                return new { items };
            }, adminOnly: true),
    ];
}
