using CheckinApp.Data;
using CheckinApp.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CheckinApp.Security;

/// <summary>
/// 外部集成 API Key 的签发 / 校验 / 吊销（2026-11-27）。
/// 明文只在生成那一刻存在（前端展示一次后即丢），库里永远只有 SHA-256 哈希。
///
/// 前缀 cka1_ 区分于 App 登录令牌的 ck1_ —— 排查日志时一眼分清「谁在调接口」。
/// </summary>
public class ApiKeyService(AppDbContext db)
{
    public const string Prefix = "cka1_";

    /// <summary>读写级别常量（存库用小写，避免大小写漂移）</summary>
    public const string AccessRead = "read";
    public const string AccessReadWrite = "readwrite";

    /// <summary>签发一枚新 Key。modules 传权限码集合，自动与管理员标识归一化后落库。</summary>
    public (string Key, ApiKey Row) Issue(int userId, string name, string access, IEnumerable<string> modules, bool isAdmin)
    {
        var raw = Prefix + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var mods = isAdmin
            ? "[]"   // 管理员 Key 全数据，范围用不上；存空数组避免歧义
            : JsonSerializer.Serialize(modules.Select(m => m.Trim()).Where(m => m.Length > 0).Distinct().ToList());

        var row = new ApiKey
        {
            UserId = userId,
            Name = Cut(name, 40),
            TokenHash = Hash(raw),
            Access = isAdmin ? AccessReadWrite : (access == AccessReadWrite ? AccessReadWrite : AccessRead),
            Modules = mods,
            IsAdmin = isAdmin,
        };
        db.ApiKeys.Add(row);
        db.SaveChanges();
        return (raw, row);
    }

    /// <summary>校验明文 Key；有效返回对应行（顺带刷 LastUsedAt，最多 1 分钟写一次库）。</summary>
    public ApiKey? Validate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var hash = Hash(raw);
        var row = db.ApiKeys.Include(k => k.User).FirstOrDefault(k => k.TokenHash == hash);
        if (row is null || row.Revoked) return null;
        if (row.ExpiresAt is { } exp && exp <= DateTime.UtcNow) return null;
        if (row.User is null || !row.User.IsActive) return null;

        if (row.LastUsedAt is null || (DateTime.UtcNow - row.LastUsedAt.Value).TotalMinutes >= 1)
        {
            row.LastUsedAt = DateTime.UtcNow;
            db.SaveChanges();
        }
        return row;
    }

    /// <summary>吊销一枚自己的 Key（管理员可吊销任意人的，由调用方把关）。</summary>
    public bool Revoke(int id, int ownerId)
    {
        var row = db.ApiKeys.FirstOrDefault(k => k.Id == id && k.UserId == ownerId);
        if (row is null || row.Revoked) return false;
        row.Revoked = true;
        db.SaveChanges();
        return true;
    }

    /// <summary>某用户的 Key 列表（管理 UI 用，不含明文）。</summary>
    public List<ApiKey> ListForUser(int userId) =>
        db.ApiKeys.Where(k => k.UserId == userId).OrderByDescending(k => k.Id).ToList();

    /// <summary>解析落库的范围 JSON；脏数据当空范围（宁可少给权限，不放大）。</summary>
    public static List<string> ParseModules(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException) { return []; }
    }

    private static string Hash(string raw) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n];
}
