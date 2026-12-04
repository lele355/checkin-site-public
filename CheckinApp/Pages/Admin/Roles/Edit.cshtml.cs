using CheckinApp.Data;
using CheckinApp.Models;
using CheckinApp.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace CheckinApp.Pages.Admin.Roles;

[Authorize(Policy = "perm:admin.roles")]
public class EditModel(AppDbContext db) : PageModel
{
    private readonly AppDbContext _db = db;

    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsBuiltin { get; set; }
    public HashSet<string> CurrentPerms { get; set; } = [];

    [BindProperty] public string? NameIn { get; set; }
    [BindProperty] public string? DescriptionIn { get; set; }
    [BindProperty] public string[]? Permissions { get; set; }
    public string? Error { get; private set; }

    public async Task<IActionResult> OnGetAsync(int id)
    {
        Id = id;
        var role = await _db.Roles.Include(r => r.RolePermissions).ThenInclude(rp => rp.Permission)
            .FirstOrDefaultAsync(r => r.Id == id);
        if (role is null) return NotFound();
        Name = role.Name;
        Description = role.Description;
        IsBuiltin = role.IsBuiltin;
        CurrentPerms = role.RolePermissions.Select(rp => rp.Permission!.Code).ToHashSet();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int id)
    {
        Id = id;
        var role = await _db.Roles.Include(r => r.RolePermissions).FirstOrDefaultAsync(r => r.Id == id);
        if (role is null) return NotFound();
        IsBuiltin = role.IsBuiltin;

        // 内置角色名不可改（Seeder 依赖），非内置可改
        if (!role.IsBuiltin)
        {
            if (string.IsNullOrWhiteSpace(NameIn))
            { Error = "角色名不能为空。"; return await ReloadAsync(role); }
            if (await _db.Roles.AnyAsync(r => r.Id != id && r.Name == NameIn))
            { Error = "角色名已存在。"; return await ReloadAsync(role); }
            role.Name = NameIn!;
        }
        role.Description = DescriptionIn ?? "";

        var selected = (Permissions ?? Array.Empty<string>()).ToHashSet();
        var known = PermissionCatalog.All.Select(p => p.Code).ToHashSet();

        // 同步权限：只删真正移除的、只加真正新增的（diff，不是「全删再全加」）。
        //
        // 【2026-12-04 中期整理修】原来这里写的是 RemoveRange(全部) + Add(选中的) + 一次 SaveChanges。
        // RolePermission 是复合主键 (RoleId, PermissionId)，EF 的 CommandBatchPreparer 按 EntityState 排序，
        // Added(0) 排在 Deleted(2) 前面 —— 也就是 INSERT 先于 DELETE 执行。
        // 于是新旧集合的交集部分（新旧都有的权限，正是最常见的「只勾掉一个复选框」场景）
        // 会在 DELETE 之前就撞上 UNIQUE constraint failed: RolePermissions.RoleId, RolePermissions.PermissionId，
        // 整条 SaveChanges 抛 DbUpdateException → 500。等于角色权限编辑功能基本不可用。
        // 改成 diff 之后：交集部分的行根本不被碰（既不删也不插），冲突无从发生，SQL 也更省。
        var perms = await _db.Permissions.ToListAsync();
        var wanted = perms.Where(p => selected.Contains(p.Code) && known.Contains(p.Code)).ToList();
        var wantedIds = wanted.Select(p => p.Id).ToHashSet();
        var existing = role.RolePermissions.ToList();

        foreach (var rp in existing.Where(rp => !wantedIds.Contains(rp.PermissionId)))
            _db.RolePermissions.Remove(rp);
        foreach (var p in wanted.Where(p => existing.All(rp => rp.PermissionId != p.Id)))
            _db.RolePermissions.Add(new RolePermission { RoleId = id, PermissionId = p.Id });

        // 防全站无主：至少要有一个角色保留「用户管理」权限
        var otherHasAdmin = await _db.RolePermissions.AnyAsync(rp => rp.RoleId != id && rp.Permission!.Code == "admin.users");
        if (!otherHasAdmin && !selected.Contains("admin.users"))
        {
            // 不 SaveChanges，变更随请求结束丢弃
            Error = "至少要有一个角色保留「用户管理（admin.users）」权限，否则全站无人能进后台。已拒绝。";
            return await ReloadAsync(role);
        }

        await _db.SaveChangesAsync();
        TempData["Ok"] = $"已更新角色「{role.Name}」的权限，即时生效。";
        return RedirectToPage("/Admin/Roles/Index");
    }

    private async Task<IActionResult> ReloadAsync(Role role)
    {
        Name = role.Name; Description = role.Description;
        CurrentPerms = (Permissions ?? Array.Empty<string>()).ToHashSet();
        return Page();
    }
}
