using CheckinApp.Data;
using CheckinApp.Models;
using CheckinApp.Security;
using CheckinApp.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace CheckinApp.Pages;

/// <summary>个人主页的数据概览格子（每格=一个模块的条数，点进去就是模块首页）。</summary>
public record MeStat(string Label, string Icon, string Url, int Count);

/// <summary>资料编辑表单的共享 VM —— GET 片段页与 POST 错误响应共用一份 markup</summary>
public record MeProfileFormVm(string Username, string DisplayName, string Email, string Signature, string? Error = null);

/// <summary>修改密码表单的共享 VM</summary>
public record MePasswordFormVm(string? Error = null, string OldPassword = "", string NewPassword = "", string ConfirmPassword = "");

/// <summary>API 密钥：数据范围勾选分组（常规按模块 / 敏感单独一组）</summary>
public record KeyScopeGroup(string Label, List<(string Code, string Label, bool Sensitive)> Perms);

/// <summary>API 密钥列表行 VM（不含哈希，永不含明文）</summary>
public record ApiKeyRowVm(
    int Id, string Name, string Access, bool IsAdmin, List<string> ScopeLabels,
    DateTime CreatedAt, DateTime? LastUsedAt);

/// <summary>
/// 个人主页 —— 看的（头像/资料/加入时间/数据概览）+ 改的（昵称/邮箱/签名/密码）+ 测试数据开关。
/// 只允许改自己的资料；UserId 一律取当前登录身份，不接受表单传入（防越权改别人）。
/// </summary>
public class MeModel(AppDbContext db, CurrentUser me, ApiKeyService apiKeys, IConfiguration cfg) : PageModel
{
    private readonly AppDbContext _db = db;
    private readonly CurrentUser _me = me;
    private readonly ApiKeyService _apiKeys = apiKeys;
    private readonly IConfiguration _cfg = cfg;

    // ---------- 资料编辑绑定 ----------
    [BindProperty] public string DisplayName { get; set; } = "";
    [BindProperty] public string Email { get; set; } = "";
    [BindProperty] public string Signature { get; set; } = "";

    // ---------- 改密码绑定 ----------
    [BindProperty] public string OldPassword { get; set; } = "";
    [BindProperty] public string NewPassword { get; set; } = "";
    [BindProperty] public string ConfirmPassword { get; set; } = "";

    // ---------- 展示用 ----------
    public User? Row { get; private set; }
    public string Username => Row?.Username ?? "";
    public string RoleName => Row?.Role?.Name ?? "-";
    public DateTime CreatedAt => Row is { } r ? SiteClock.ToLocal(r.CreatedAt) : DateTime.Now;
    public DateTime? LastLoginAt => Row?.LastLoginAt is DateTime t ? SiteClock.ToLocal(t) : null;
    public bool CanUsePeriod { get; private set; }
    public List<MeStat> Stats { get; private set; } = [];
    public int SampleRows { get; private set; }

    // ---------- API 密钥 ----------
    [BindProperty] public string KeyName { get; set; } = "";
    [BindProperty] public string KeyAccess { get; set; } = "read";
    [BindProperty] public string[] KeyModules { get; set; } = [];
    [BindProperty] public bool KeyIsAdmin { get; set; }

    public List<ApiKeyRowVm> ApiKeys { get; private set; } = [];
    public List<KeyScopeGroup> KeyScopeGroups { get; private set; } = [];
    /// <summary>可创建管理员全数据 Key（持有 admin.data 才行）</summary>
    public bool CanAdminKey { get; private set; }
    /// <summary>刚生成的明文 Key（TempData 一次性透传，展示后即丢）</summary>
    public string? NewKeyPlain { get; private set; }
    public string? NewKeyName { get; private set; }
    /// <summary>MCP 服务地址：由 App:PublicUrl 拼出来（本地开发指 localhost，线上指 example.com）</summary>
    public string McpUrl { get; private set; } = "";
    /// <summary>刚生成 Key 时一起给出的整段接入配置（含明文，同样只展示一次）</summary>
    public string? NewKeyMcpGuide { get; private set; }
    /// <summary>头像字：取显示名的第一个「字」（emoji/生僻字也不会被劈成半个）</summary>
    public string Avatar =>
        string.IsNullOrWhiteSpace(DisplayName) ? "我" : StringInfo.GetNextTextElement(DisplayName.Trim());

    public async Task<IActionResult> OnGetAsync()
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");

        Row = await _db.Users.Include(u => u.Role).FirstOrDefaultAsync(u => u.Id == uid);
        if (Row is null) return RedirectToPage("/Login");

        DisplayName = Row.DisplayName;
        Email = Row.Email;
        Signature = Row.Signature;

        CanUsePeriod = _me.Has("period.use");
        Stats = await BuildStatsAsync(uid);
        SampleRows = SampleData.Count(_db, uid);
        LoadApiKeys(uid);
        return Page();
    }

    /// <summary>保存资料：昵称（≤20）/ 邮箱（可空，形如 a@b.c）/ 个性签名（≤60）。</summary>
    public async Task<IActionResult> OnPostProfileAsync()
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");
        var row = await _db.Users.FirstOrDefaultAsync(u => u.Id == uid);
        if (row is null) return RedirectToPage("/Login");

        var name = (DisplayName ?? "").Trim();
        var mail = (Email ?? "").Trim();
        var sign = (Signature ?? "").Trim();

        string? err = null;
        if (name.Length == 0) err = "昵称不能为空。";
        else if (name.Length > 20) err = "昵称最多 20 个字。";
        else if (mail.Length > 0)
        {
            var at = mail.IndexOf('@');
            if (mail.Length > 100 || at <= 0 || at == mail.Length - 1
                || mail.Any(char.IsWhiteSpace) || mail.IndexOf('@', at + 1) >= 0
                || !mail[(at + 1)..].Contains('.'))
                err = "邮箱格式看起来不对，示例：you@example.com（也可以留空）。";
        }
        else if (sign.Length > 60) err = "个性签名最多 60 个字。";

        if (err is not null)
        {
            // 200 重绘弹窗片段：错误内联 + 已填值保留 + 防伪令牌重新输出
            var vm = new MeProfileFormVm(row.Username, name, mail, sign, err);
            return new PartialViewResult { ViewName = "_MeProfileForm", ViewData = new ViewDataDictionary<MeProfileFormVm>(ViewData, vm) };
        }

        row.DisplayName = name;
        row.Email = mail;
        row.Signature = sign;
        await _db.SaveChangesAsync();

        TempData["Ok"] = "资料已保存。";
        return RedirectToPage();
    }

    /// <summary>改密码：校验旧密码 → 新密码强度 → 两次一致 → 不能与旧密码相同。</summary>
    public async Task<IActionResult> OnPostPasswordAsync()
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");

        var user = await _db.Users.FindAsync(uid);
        if (user is null) return RedirectToPage("/Login");

        string? err = null;
        if (!PasswordHasher.Verify(OldPassword, user.PasswordHash))
            err = "当前密码不正确。";
        else if (NewPassword.Length < 8 || !NewPassword.Any(char.IsLetter) || !NewPassword.Any(char.IsDigit))
            err = "新密码至少 8 位，且须同时包含字母和数字。";
        else if (NewPassword != ConfirmPassword)
            err = "两次输入的新密码不一致。";
        else if (PasswordHasher.Verify(NewPassword, user.PasswordHash))
            err = "新密码不能与当前密码相同。";

        if (err is not null)
        {
            var vm = new MePasswordFormVm(err, OldPassword ?? "", "", "");
            return new PartialViewResult { ViewName = "_MePasswordForm", ViewData = new ViewDataDictionary<MePasswordFormVm>(ViewData, vm) };
        }

        user.PasswordHash = PasswordHasher.Hash(NewPassword);
        await _db.SaveChangesAsync();
        TempData["Ok"] = "密码已更新，其它设备需要重新登录";
        return RedirectToPage();
    }

    /// <summary>一键生成测试数据（已有则跳过，不会重复堆）。</summary>
    public async Task<IActionResult> OnPostSampleAsync()
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");

        var added = SampleData.Seed(_db, uid, _me.Has("period.use"));
        TempData["Ok"] = added > 0
            ? $"已生成 {added} 条测试数据，全部带「{SampleData.Mark}」前缀，随时可一键清除。"
            : "已有测试数据，未重复生成（想重来请先清除）。";
        return RedirectToPage();
    }

    /// <summary>一键清除测试数据（只删带「【测试】」标记的行，真实数据不动）。</summary>
    public async Task<IActionResult> OnPostClearSampleAsync()
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");

        var removed = SampleData.Remove(_db, uid);
        TempData["Ok"] = removed > 0
            ? $"已清除 {removed} 条测试数据。"
            : "没有找到测试数据。";
        return RedirectToPage();
    }

    /// <summary>MCP 端点的公开地址：配置了 App:PublicUrl 就用它（线上固定 example.com），否则回落到当前请求。</summary>
    private string BuildMcpUrl()
    {
        var root = (_cfg["App:PublicUrl"] ?? "").Trim().TrimEnd('/');
        if (root.Length == 0) root = $"{Request.Scheme}://{Request.Host}";
        return root + "/api/mcp";
    }

    /// <summary>
    /// 给 AI 助手的一整段接入配置 —— 与 App「API 密钥」弹层里的文案逐字一致（红线 0.1 双端一致）。
    /// 只给一串 cka1_… 用户还得翻文档才知道往哪填；这里把地址、鉴权、"这是什么数据"、
    /// "第一步先 tools/list" 一次写全，复制完粘进对话框就能接上。
    /// </summary>
    private string BuildMcpGuide(string key)
    {
        // JSON 结尾连着 4 个右大括号，内插原始字符串会把它们当成插值的收尾（CS9007），
        // 所以这一行先单独拼好，再整体嵌进提示词里。
        var json = "{\"mcpServers\":{\"checkin\":{\"type\":\"http\",\"url\":\"" + McpUrl +
                   "\",\"headers\":{\"Authorization\":\"Bearer " + key + "\"}}}}";
        return $$"""
            帮我接入「Checkin 生活管理站」的 MCP 服务（Streamable HTTP）。

            地址：{{McpUrl}}
            认证：请求头 Authorization: Bearer {{key}}

            这是我自己的个人生活数据库：日程、备忘、习惯打卡、记账、课表、纪念日、心情、健康等。
            接好后先调用 tools/list 看看有哪些工具，再按需要查询或写入。

            如果客户端要求 JSON 配置，用这段：
            {{json}}
            """;
    }

    /// <summary>
    /// 生成 API 密钥：范围勾选 ∩ 本人角色权限（防表单伪造越权）；明文经 TempData 一次性透传。
    /// 管理员 Key 仅限持有 admin.data 的账号，创建即 readwrite + 全范围。
    /// </summary>
    public IActionResult OnPostKeyCreateAsync()
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");

        var name = (KeyName ?? "").Trim();
        if (name.Length == 0)
        {
            TempData["Err"] = "给这枚 Key 起个名字吧。";
            return RedirectToPage();
        }

        var isAdmin = KeyIsAdmin && _me.Has("admin.data");
        var mine = _me.PermissionCodes();
        var mods = isAdmin
            ? new List<string>()
            : KeyModules.Where(mine.Contains).Distinct().ToList();

        if (!isAdmin && mods.Count == 0)
        {
            TempData["Err"] = "至少勾选一项数据范围。";
            return RedirectToPage();
        }

        var (key, row) = _apiKeys.Issue(uid, name, KeyAccess, mods, isAdmin);
        TempData["Ok"] = "Key 已生成，明文只显示这一次，请立刻复制保存。";
        TempData["ApiKeyNew"] = key;
        TempData["ApiKeyNewName"] = row.Name;
        return RedirectToPage();
    }

    /// <summary>吊销一枚自己的 Key（即刻失效）。</summary>
    public IActionResult OnPostKeyRevokeAsync(int id)
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");
        TempData["Ok"] = _apiKeys.Revoke(id, uid) ? "已吊销。" : "没找到这枚 Key。";
        return RedirectToPage();
    }

    /// <summary>Key 列表 + 范围勾选分组（常规按模块、敏感单独一组；admin.* 不进普通范围，管理员走 KeyIsAdmin）。</summary>
    private void LoadApiKeys(int uid)
    {
        NewKeyPlain = TempData["ApiKeyNew"] as string;
        NewKeyName = TempData["ApiKeyNewName"] as string;
        CanAdminKey = _me.Has("admin.data");

        McpUrl = BuildMcpUrl();
        if (NewKeyPlain is { Length: > 0 } plain) NewKeyMcpGuide = BuildMcpGuide(plain);

        var mine = _me.PermissionCodes();
        var sensitive = PermissionCatalog.SensitivePerms.ToHashSet();

        // 吊销过的不再出现在页面上（2026-12-02 站主：「删了就清理掉」）——
        // 库里保留 Revoked 标记，已流出的 Key 吊销后永远用不了，这里只是不留「已吊销」占位
        var rows = _apiKeys.ListForUser(uid).Where(k => !k.Revoked);
        ApiKeys = rows.Select(k =>
        {
            var codes = k.IsAdmin ? ["admin.data"] : ApiKeyService.ParseModules(k.Modules);
            var labels = codes
                .Select(c => PermissionCatalog.PermLabels.TryGetValue(c, out var l) ? l : c)
                .ToList();
            return new ApiKeyRowVm(
                k.Id, k.Name, k.Access, k.IsAdmin, labels,
                SiteClock.ToLocal(k.CreatedAt),
                k.LastUsedAt is { } t ? SiteClock.ToLocal(t) : null);
        }).ToList();

        // 勾选范围 = 本人权限 − admin.*（管理员能力只走 KeyIsAdmin 通道）
        // − games/calc/ai（对局、计算器、AI 对话不是「数据」，且 AI 套娃调 AI 没有意义）
        var grantable = mine
            .Where(c => !c.StartsWith("admin.") && !c.StartsWith("games.") && c != "calc.use" && c != "ai.use")
            .ToList();

        KeyScopeGroups =
        [
            .. grantable
                .Where(c => !sensitive.Contains(c))
                .GroupBy(c => c.Split('.')[0])
                .OrderBy(g => g.Key)
                .Select(g => new KeyScopeGroup(
                    PermissionCatalog.ModuleLabels.TryGetValue(g.Key, out var ml) ? ml : g.Key,
                    g.Select(c => (c, PermLabel(c), false)).ToList())),
            new KeyScopeGroup("敏感数据",
                PermissionCatalog.SensitivePerms
                    .Where(mine.Contains)
                    .Select(c => (c, PermLabel(c), true)).ToList()),
        ];
        KeyScopeGroups.RemoveAll(g => g.Perms.Count == 0);

        static string PermLabel(string code) =>
            PermissionCatalog.PermLabels.TryGetValue(code, out var l) ? l : code;
    }

    /// <summary>数据概览：只统计当前用户有权限的模块（没权限的格子不出现，免得点进去被挡）。</summary>
    private async Task<List<MeStat>> BuildStatsAsync(int uid)
    {
        var list = new List<MeStat>();

        if (_me.Has("schedule.use"))
            list.Add(new("日程", "calendar", "/Schedule", await _db.Schedules.CountAsync(x => x.UserId == uid)));
        if (_me.Has("memo.use"))
            list.Add(new("备忘", "note", "/Memo", await _db.Memos.CountAsync(x => x.UserId == uid)));
        if (_me.Has("habits.use"))
            list.Add(new("打卡", "check", "/Habits", await _db.HabitCheckins.CountAsync(x => x.UserId == uid)));
        if (_me.Has("courses.use"))
            list.Add(new("课程", "grid", "/Courses", await _db.Courses.CountAsync(x => x.UserId == uid)));
        if (_me.Has("anniversary.use"))
            list.Add(new("纪念日", "heart", "/Anniversaries", await _db.Anniversaries.CountAsync(x => x.UserId == uid)));
        if (_me.Has("expense.use"))
            list.Add(new("记账", "wallet", "/Expenses", await _db.Expenses.CountAsync(x => x.UserId == uid)));
        if (_me.Has("board.use"))
            list.Add(new("留言", "chat", "/Board", await _db.BoardMessages.CountAsync(x => x.UserId == uid)));
        if (_me.Has("period.use"))
            list.Add(new("经期", "drop", "/Period", await _db.PeriodRecords.CountAsync(x => x.UserId == uid)));

        // 邮箱只统计「绑定了几个账号」，不播测试数据也没有内容语义，放进来总是 0，容易看成 bug —— 不放。
        return list;
    }
}
