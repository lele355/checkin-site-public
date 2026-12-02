using CheckinApp.Data;
using CheckinApp.Security;
using CheckinApp.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CheckinApp.Api;

/// <summary>
/// API 密钥自助管理（App「我的 → API 密钥」调用；网页端走 Me 页 Razor handler，同源数据）—— 2026-11-27。
///
/// 两条硬规则：
///   1. 只允许登录态（App 令牌 ck1_ / Cookie）调用 —— API Key 不能生 API Key（防密钥自我繁殖）；
///   2. 生成时的范围勾选必须与本人角色权限取交集（防表单伪造越权），与网页端同一规则。
/// 明文只在生成那一刻返回一次，库里永远只有哈希。
/// </summary>
public static class KeysApi
{
    public record KeyCreateReq(string? Name, string? Access, string[]? Modules, bool IsAdmin);

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1/keys").RequireAuthorization();

        // ---------- 列表 + 可选范围（生成表单的数据源） ----------
        g.MapGet("", ([FromServices] ApiKeyService keys,
                      [FromServices] CurrentUser me, HttpContext ctx) =>
        {
            if (ctx.User.Identity?.AuthenticationType == "ApiKey")
                return ApiKit.Forbidden("密钥管理只允许登录态调用");
            var uid = ApiKit.MeId(ctx);

            // 吊销过的 Key 不再回给界面（2026-12-02 站主要求「删了就清理掉」）——
            // 库里仍留 Revoked 标记，已流出的 Key 一旦吊销就永远用不了，这里只是不显示占位
            var items = keys.ListForUser(uid).Where(k => !k.Revoked).Select(k => new
            {
                id = k.Id,
                name = k.Name,
                access = k.Access,
                isAdmin = k.IsAdmin,
                modules = ApiKeyService.ParseModules(k.Modules),
                moduleLabels = ApiKeyService.ParseModules(k.Modules)
                    .Select(c => PermissionCatalog.PermLabels.TryGetValue(c, out var l) ? l : c).ToList(),
                createdAt = ApiKit.StampUtc(k.CreatedAt),
                lastUsedAt = ApiKit.StampUtc(k.LastUsedAt),
            }).ToList();

            return ApiKit.Ok(new
            {
                items,
                scopeGroups = ScopeGroups(me),
                canAdmin = me.Has("admin.data"),
            });
        });

        // ---------- 生成（明文一次性返回） ----------
        g.MapPost("", (KeyCreateReq req, [FromServices] ApiKeyService keys,
                      [FromServices] CurrentUser me, HttpContext ctx) =>
        {
            if (ctx.User.Identity?.AuthenticationType == "ApiKey")
                return ApiKit.Forbidden("密钥管理只允许登录态调用");
            var uid = ApiKit.MeId(ctx);

            var name = ApiKit.Req(req.Name, "名称", 40);
            var isAdmin = req.IsAdmin && me.Has("admin.data");
            var mine = me.PermissionCodes();
            var mods = isAdmin
                ? new List<string>()
                : (req.Modules ?? []).Where(mine.Contains).Distinct().ToList();

            if (!isAdmin && mods.Count == 0)
                return ApiKit.Err("至少勾选一项数据范围");

            var (key, row) = keys.Issue(uid, name, req.Access ?? "read", mods, isAdmin);
            return ApiKit.Ok(new { key, id = row.Id, name = row.Name });
        });

        // ---------- 吊销 ----------
        g.MapPost("/{id:int}/revoke", (int id, [FromServices] ApiKeyService keys, HttpContext ctx) =>
        {
            if (ctx.User.Identity?.AuthenticationType == "ApiKey")
                return ApiKit.Forbidden("密钥管理只允许登录态调用");
            var uid = ApiKit.MeId(ctx);
            return keys.Revoke(id, uid) ? ApiKit.Ok() : ApiKit.NotFound("没找到这枚 Key");
        });
    }

    /// <summary>范围勾选分组（与网页 Me 页同规则）：常规按模块、敏感单独一组，admin/games/calc/ai 不进普通范围。</summary>
    private static object ScopeGroups(CurrentUser me)
    {
        var mine = me.PermissionCodes();
        var sensitive = PermissionCatalog.SensitivePerms.ToHashSet();

        var normal = mine
            .Where(c => !c.StartsWith("admin.") && !c.StartsWith("games.") && c != "calc.use" && c != "ai.use")
            .Where(c => !sensitive.Contains(c))
            .GroupBy(c => c.Split('.')[0])
            .OrderBy(g => g.Key)
            .Select(g => new
            {
                label = PermissionCatalog.ModuleLabels.TryGetValue(g.Key, out var ml) ? ml : g.Key,
                perms = g.Select(c => new
                {
                    code = c,
                    label = PermissionCatalog.PermLabels.TryGetValue(c, out var l) ? l : c,
                    sensitive = false,
                }).ToList(),
            }).ToList();

        var sens = PermissionCatalog.SensitivePerms
            .Where(mine.Contains)
            .Select(c => new
            {
                code = c,
                label = PermissionCatalog.PermLabels.TryGetValue(c, out var l) ? l : c,
                sensitive = true,
            }).ToList();
        if (sens.Count > 0) normal.Add(new { label = "敏感数据", perms = sens });

        return normal;
    }
}
