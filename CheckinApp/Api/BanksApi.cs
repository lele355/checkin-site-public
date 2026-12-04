using CheckinApp.Services.QuestionBank;
using Microsoft.AspNetCore.Mvc;

namespace CheckinApp.Api;

/// <summary>
/// 题库清单接口（2026-12-02）。
///
/// 只有两个只读端点，都返回 1 KB 以内的小 JSON：
///   GET /api/v1/banks            → 所有题库的当前版本（App 首页比对版本用）
///   GET /api/v1/banks/{id}       → 单题库 + 历史版本（管理页/更新说明用）
///
/// 真正的题目不走这里 —— 题目在 wwwroot/download/banks/*.zip 里由 nginx 直出，
/// App 下载一次后做题完全不联网。这里只负责「有没有新版本」。
/// 两处都带 ETag：版本没变时回 304，连 body 都不产生。
/// </summary>
public static class BanksApi
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1/banks").RequireAuthorization();

        // ---------- 列表 ----------
        g.MapGet("", (HttpContext ctx, [FromServices] IWebHostEnvironment env) =>
        {
            // 大小写兼容由 BankStore.DataRoot 负责（Linux 区分大小写，见那里的注释）
            var root = BankStore.BanksRoot(env.ContentRootPath);
            var items = new List<BankManifest>();

            if (Directory.Exists(root))
            {
                foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
                {
                    var id = Path.GetFileName(dir);
                    var idx = BankStore.Load(env.ContentRootPath, id);
                    if (idx.CurrentManifest is { } m) items.Add(m);
                }
            }

            var etag = "\"banks-" + string.Join('_', items.Select(i => $"{i.BankId}.{i.Version}")) + "\"";
            if (ctx.Request.Headers.IfNoneMatch.ToString() == etag)
                return Results.StatusCode(304);

            ctx.Response.Headers.ETag = etag;
            ctx.Response.Headers.CacheControl = "no-cache";
            return ApiKit.Ok(new { items });
        });

        // ---------- 单题库 ----------
        g.MapGet("/{bankId}", (string bankId, HttpContext ctx, [FromServices] IWebHostEnvironment env) =>
        {
            // 路径参数先过白名单：BankDir 也会兜一道，这里只是把「非法 ID」翻译成体面的 400
            // 而不是 500（BankDir 抛 ArgumentException 会变成未处理异常）。
            if (!BankStore.IsValidId(bankId))
                return ApiKit.Err("题库 ID 不合法", 400);

            var idx = BankStore.Load(env.ContentRootPath, bankId);
            if (idx.CurrentManifest is not { } current)
                return ApiKit.Err("这个题库还没有发布", 404);

            var etag = $"\"{bankId}-{current.Version}\"";
            if (ctx.Request.Headers.IfNoneMatch.ToString() == etag)
                return Results.StatusCode(304);

            ctx.Response.Headers.ETag = etag;
            ctx.Response.Headers.CacheControl = "no-cache";

            return ApiKit.Ok(new
            {
                bank = current,
                versions = idx.Versions.Select(v => new
                {
                    v.Version,
                    v.PublishedAt,
                    v.QuestionCount,
                    v.SizeBytes,
                    v.Changelog,
                    current = v.Version == idx.Current,
                }),
            });
        });
    }
}
