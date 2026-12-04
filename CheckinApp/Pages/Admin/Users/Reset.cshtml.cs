using CheckinApp.Data;
using CheckinApp.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CheckinApp.Pages.Admin.Users;

[Authorize(Policy = "perm:admin.users")]
public class ResetModel(AppDbContext db, ApiTokenService tokens) : PageModel
{
    private readonly AppDbContext _db = db;
    private readonly ApiTokenService _tokens = tokens;

    public int Id { get; set; }
    public string Username { get; set; } = "";
    [BindProperty] public string Password { get; set; } = "";
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(int id)
    {
        Id = id;
        var user = await _db.Users.FindAsync(id);
        if (user is null) return NotFound();
        Username = user.Username;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int id)
    {
        Id = id;
        var user = await _db.Users.FindAsync(id);
        if (user is null) return NotFound();
        Username = user.Username;

        if (Password.Length < 8 || !Password.Any(char.IsLetter) || !Password.Any(char.IsDigit))
        { Error = "新临时密码至少 8 位，且须同时含字母与数字。"; return Page(); }

        user.PasswordHash = PasswordHasher.Hash(Password);
        user.MustChangePassword = true;   // 重置后再次强制改
        await _db.SaveChangesAsync();

        // 【2026-12-04 中期整理修】重置密码必须连 App 登录态一起作废。
        // 原来这里只改密码哈希就完事了，而同功能的 API 端（AdminApi.cs:117）一直有 tokens.RevokeAll ——
        // 结果是「网页端重置密码」这个安全动作对 App 端**完全无效**：对方手机上那枚 Bearer 令牌
        // 还能继续用最多 180 天（ApiToken 默认有效期）。账号疑似泄露时管理员重置了密码，
        // 攻击者却照样能以该账号身份读写数据 —— 这比不重置还危险，因为它制造了「已经处理过了」的错觉。
        _tokens.RevokeAll(user.Id);

        TempData["Ok"] = $"已重置「{user.Username}」的密码并作废其全部 App 登录态。该用户下次登录会被要求改成自己的密码。";
        return RedirectToPage("/Admin/Users/Index");
    }
}
