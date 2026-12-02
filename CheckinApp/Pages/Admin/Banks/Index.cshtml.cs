using System.Text;
using System.Text.RegularExpressions;
using CheckinApp.Services;
using CheckinApp.Services.QuestionBank;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CheckinApp.Pages.Admin.Banks;

/// <summary>
/// 题库管理（2026-12-02）。
///
/// 四步：贴整理稿 → 保存并解析 → 看异常清单 → 发布成包。
/// 刻意**不提供在线改题**（站主定）：异常题只在清单里列出来，回整理稿改完再贴一次。
/// 发布产物落到 wwwroot/download/banks/*.zip 由 nginx 直接发，版本索引落到 data/banks/809/index.json。
/// </summary>
[Authorize(Policy = "perm:admin.banks")]
public class IndexModel(IWebHostEnvironment env) : PageModel
{
    private const string BankId = "809";

    public BankIndex Index { get; set; } = new();
    public BankParseResult? Parsed { get; set; }
    public string Source { get; set; } = "";
    public string DefaultVersion { get; set; } = "";

    /// <summary>异常题（含低质量与各类诊断），给「质检」表用。</summary>
    public List<ParsedQuestion> Issues { get; set; } = [];

    public void OnGet()
    {
        DefaultVersion = SiteClock.Now.ToString("yyyy.MM.dd");

        var root = env.ContentRootPath;
        Index = BankStore.Load(root, BankId);
        Source = BankStore.LoadSource(root, BankId) ?? "";

        if (!string.IsNullOrWhiteSpace(Source))
        {
            Parsed = BankParser.Parse(Source);
            Issues = Parsed.Questions
                .Where(q => q.Issues.Count > 0)
                .OrderBy(q => q.Year).ThenBy(q => q.Type).ThenBy(q => q.No)
                .ToList();
        }
    }

    // ---------- 保存整理稿并解析 ----------
    public IActionResult OnPostAnalyze(string? markdown, IFormFile? file)
    {
        var content = markdown ?? "";

        // 264 KB 的整理稿粘进 textarea 又慢又容易截断，优先走文件上传
        if (file is { Length: > 0 })
        {
            using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8);
            content = reader.ReadToEnd();
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            TempData["Err"] = "内容为空：选个 .md 文件，或展开文本框粘贴。";
            return RedirectToPage();
        }

        var root = env.ContentRootPath;
        BankStore.SaveSource(root, BankId, content);

        var parsed = BankParser.Parse(content);
        TempData["Ok"] = parsed.Total == 0
            ? "已保存，但一题都没解析出来 —— 检查标题层级（# 选择题 / ## 2004年 / ### 1．题干）是否完整。"
            : $"已保存并解析：{parsed.Total} 题，其中 {parsed.Questions.Count(q => q.Issues.Count > 0)} 题有诊断。";

        return RedirectToPage();
    }

    // ---------- 发布 ----------
    public IActionResult OnPostPublish(string? version, string? changelog, int minAppVersion)
    {
        var root = env.ContentRootPath;
        var src = BankStore.LoadSource(root, BankId);

        if (string.IsNullOrWhiteSpace(src))
        {
            TempData["Err"] = "还没有整理稿，先在上面保存一次。";
            return RedirectToPage();
        }

        version = (version ?? "").Trim();
        if (!Regex.IsMatch(version, @"^\d{4}\.\d{2}\.\d{2}$"))
        {
            TempData["Err"] = "版本号写成 年.月.日，例如 2026.12.01（它会参与包文件名排序）。";
            return RedirectToPage();
        }

        var parsed = BankParser.Parse(src);
        if (parsed.Total == 0)
        {
            TempData["Err"] = "解析出 0 题，拒绝发布。";
            return RedirectToPage();
        }

        try
        {
            var result = BankPublisher.Build(parsed, new BankBuildOptions(
                BankId: BankId,
                Title: "长安大学 809 机械设计",
                Subtitle: "2002—2021 真题分类整理",
                Version: version,
                Changelog: (changelog ?? "").Trim(),
                MinAppVersion: minAppVersion <= 0 ? 88 : minAppVersion,
                DownloadDir: BankStore.DownloadDir(root)));

            BankStore.Publish(root, result);

            var trimmed = BankPublisher.TrimOldPackages(BankStore.DownloadDir(root), BankId, keep: 3);

            TempData["Ok"] = $"已发布 v{version}：{result.QuestionCount} 题 / {result.ZipBytes / 1024.0:F0} KB / sha256 {result.Manifest.Sha256![..12]}…"
                             + (trimmed.Count > 0 ? $"（清理旧包 {string.Join("、", trimmed)}）" : "");
        }
        catch (Exception ex)
        {
            TempData["Err"] = "打包失败：" + ex.Message;
        }

        return RedirectToPage();
    }

    // ---------- 切换当前版本 ----------
    public IActionResult OnPostSwitch(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            TempData["Err"] = "没指定版本。";
            return RedirectToPage();
        }

        BankStore.SwitchTo(env.ContentRootPath, BankId, version.Trim());
        TempData["Ok"] = $"已把 v{version} 设为当前版本（App 下次检查更新时生效）。";
        return RedirectToPage();
    }
}
