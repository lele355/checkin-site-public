using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CheckinApp.Pages.Practice;

/// <summary>
/// 刷题在网页端的唯一落点（2026-12-02）。
/// 站主定：网页不做刷题，题目只在 App 里离线做。
/// 这个页面存在的意义是「别让人点到 404」—— 侧栏已用 AppOnly 过滤，
/// 但收藏夹、输入网址、旧链接都可能直接进来。
/// </summary>
[Authorize(Policy = "perm:practice.use")]
public class IndexModel : PageModel
{
    public void OnGet()
    {
    }
}
