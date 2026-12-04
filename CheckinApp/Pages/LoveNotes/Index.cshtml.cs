using CheckinApp.Data;
using CheckinApp.Models;
using CheckinApp.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace CheckinApp.Pages.LoveNotes;

/// <summary>
/// 小纸条 —— 情侣大类独立页（2026-11-02 站主定：从情侣空间摘出放侧栏）。
/// 双方互见，只能删自己的。
/// </summary>
[Authorize(Policy = "perm:couples.view")]
public class IndexModel(AppDbContext db, CurrentUser me, CoupleScope couple) : PageModel
{
    private readonly AppDbContext _db = db;
    private readonly CurrentUser _me = me;
    private readonly CoupleScope _couple = couple;

    public List<LoveNote> Notes { get; private set; } = [];

    [BindProperty] public string NoteContent { get; set; } = "";
    public string? Error { get; private set; }

    public IActionResult OnGet()
    {
        // 【2026-12-04 中期整理修】小纸条是情侣域数据，原来这里全表扫描：
        // 任何拿到 couples.view 的人（哪怕根本不是那两个人）都能读到**全站所有用户**的私密留言。
        // 双重围栏：① 调用者必须真的是情侣成员；② 查询按情侣域成员过滤。
        // （与 Couples/Index、工作台的 LastNote 三处一起改的 —— 原来这三处都漏了。）
        if (!_couple.SelfIsMember()) return RedirectToPage("/Index");
        var uids = _couple.MemberUids();
        Notes = _db.LoveNotes.Include(n => n.FromUser)
            .Where(n => uids.Contains(n.FromUserId))
            .OrderByDescending(n => n.CreatedAt)
            .Take(100)
            .ToList();
        return Page();
    }

    public IActionResult OnPost()
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");
        if (string.IsNullOrWhiteSpace(NoteContent))
        { Error = "小纸条不能是空的。"; OnGet(); return Page(); }
        _db.LoveNotes.Add(new LoveNote
        {
            FromUserId = uid,
            Content = NoteContent.Trim(),
            CreatedAt = DateTime.UtcNow,
        });
        _db.SaveChanges();
        return RedirectToPage();
    }

    public IActionResult OnPostDelete(int id)
    {
        if (_me.UserId is not int uid) return RedirectToPage("/Login");
        var n = _db.LoveNotes.FirstOrDefault(x => x.Id == id && x.FromUserId == uid);
        if (n is null) return NotFound();
        _db.LoveNotes.Remove(n);
        _db.SaveChanges();
        return RedirectToPage();
    }
}
