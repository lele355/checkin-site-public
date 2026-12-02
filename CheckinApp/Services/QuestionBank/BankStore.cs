using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheckinApp.Services.QuestionBank;

/// <summary>某个题库的版本索引（全部落在 data/banks/{bankId}/index.json，不进数据库）。</summary>
public sealed class BankIndex
{
    public string BankId { get; set; } = "";

    /// <summary>当前生效的版本号；空 = 还没发布过。</summary>
    public string Current { get; set; } = "";

    /// <summary>已发布版本，新的在前。</summary>
    public List<BankManifest> Versions { get; set; } = [];

    [JsonIgnore]
    public BankManifest? CurrentManifest
        => Versions.FirstOrDefault(v => v.Version == Current) ?? Versions.FirstOrDefault();
}

/// <summary>
/// 题库包的存放与索引（2026-12-02）。
///
/// 为什么用文件而不是新建一张表：
///   - 题库包本身就是静态文件，版本信息与文件同生共死，放一起不会出现「表里有记录但包丢了」；
///   - 发布 = 写文件 + 改一个 index.json，回滚 = 改 current 字段，都不需要动 EF 迁移；
///   - 这站是单人维护，不需要审计谁在几点发了什么。
/// 目录约定：
///   data/banks/{bankId}/index.json     版本索引（含 current）
///   data/banks/{bankId}/source.md      最近一次上传的整理稿
///   wwwroot/download/banks/*.zip       公开下载的包（nginx 直接 serve）
/// </summary>
public static class BankStore
{
    public static readonly JsonSerializerOptions IndexJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string BankDir(string contentRoot, string bankId)
        => Path.Combine(contentRoot, "data", "banks", bankId);

    public static string DownloadDir(string contentRoot)
        => Path.Combine(contentRoot, "wwwroot", "download", "banks");

    public static BankIndex Load(string contentRoot, string bankId)
    {
        var file = Path.Combine(BankDir(contentRoot, bankId), "index.json");
        if (!File.Exists(file)) return new BankIndex { BankId = bankId };

        try
        {
            var json = File.ReadAllText(file);
            var idx = JsonSerializer.Deserialize<BankIndex>(json, IndexJson) ?? new BankIndex();
            idx.BankId = string.IsNullOrWhiteSpace(idx.BankId) ? bankId : idx.BankId;
            return idx;
        }
        catch
        {
            // 索引坏了不能让 App 拉不到题库：退回空索引，管理页会提示重新发布
            return new BankIndex { BankId = bankId };
        }
    }

    public static void Save(string contentRoot, BankIndex idx)
    {
        var dir = BankDir(contentRoot, idx.BankId);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "index.json");
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(idx, IndexJson));
        File.Move(tmp, file, overwrite: true);
    }

    /// <summary>把刚打好的包登记进索引，并设为当前版本。</summary>
    public static BankIndex Publish(string contentRoot, BankBuildResult result, bool makeCurrent = true)
    {
        var idx = Load(contentRoot, result.Manifest.BankId);

        idx.Versions.RemoveAll(v => v.Version == result.Manifest.Version);
        idx.Versions.Insert(0, result.Manifest);
        if (makeCurrent || string.IsNullOrWhiteSpace(idx.Current)) idx.Current = result.Manifest.Version;

        Save(contentRoot, idx);
        return idx;
    }

    public static void SwitchTo(string contentRoot, string bankId, string version)
    {
        var idx = Load(contentRoot, bankId);
        if (idx.Versions.All(v => v.Version != version)) return;
        idx.Current = version;
        Save(contentRoot, idx);
    }

    public static void SaveSource(string contentRoot, string bankId, string markdown)
    {
        var dir = BankDir(contentRoot, bankId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "source.md"), markdown);
    }

    public static string? LoadSource(string contentRoot, string bankId)
    {
        var file = Path.Combine(BankDir(contentRoot, bankId), "source.md");
        return File.Exists(file) ? File.ReadAllText(file) : null;
    }
}
