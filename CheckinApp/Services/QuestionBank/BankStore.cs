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
    /// <summary>
    /// 题库 ID 白名单：只收「字母/数字/连字符/下划线」，1~32 位。
    ///
    /// 【为什么必须有】bankId 来自路由参数（GET /api/v1/banks/{bankId}），
    /// 未经校验就 Path.Combine 进 data/banks/ 后，攻击者可以用 `../../../etc` 之类的
    /// 相对路径读到站点外名为 index.json 的文件（Load 走 File.ReadAllText）。
    /// 虽然只反序列化出 BankManifest 那几个字段、泄露面很窄，但「路径参数直接拼盘」这个
    /// 模式本身不该存在 —— 入口校验 + BankDir 兜底两道闸，谁漏了另一道还在。
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex IdPattern =
        new(@"^[A-Za-z0-9_-]{1,32}$", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static bool IsValidId(string? bankId) =>
        !string.IsNullOrEmpty(bankId) && IdPattern.IsMatch(bankId);

    public static readonly JsonSerializerOptions IndexJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// 数据根目录名 —— 大小写必须兼容，详见 <see cref="DataRoot"/>。
    /// 约定「Data」（与源树、发布包、dotnet 默认项目结构一致）。
    /// </summary>
    private const string PreferredDataDirName = "Data";

    /// <summary>
    /// 解析题库数据根目录，按 <see cref="PreferredDataDirName"/> → "data" 的顺序取第一个真实存在的。
    ///
    /// 【为什么不能写死一个名字 —— 2026-12-04 中期整理抓到的线上级隐患】
    /// Windows/macOS 文件系统大小写不敏感，写死 "data" 或 "Data" 都能跑；
    /// 但 Linux 线上区分大小写，而这条链上的三处各说各话：
    ///   · 源树与发布包是 `Data/banks/...`（大写，tar 包里实测 `./Data/banks/809/index.json`）；
    ///   · 部署脚本 deploy_app.sh 备份/回填的是 `/var/www/checkin/data`（小写，且 `rm -rf` 后回填旧库）；
    ///   · tar 的 `--exclude=data` 区分大小写，拦不住大写的 Data，于是 Data/banks 被带进了包。
    /// 结果：线上 `Data/banks` 在、`data/banks` 不在 → Directory.Exists 假 → /api/v1/banks 返回空 items、
    /// 单题库 404，App 拉不到题库版本、压根不触发下载，**刷题模块整体不可用**（静态 zip 还在，nginx 能直出，
    /// 但 App 不知道有新版）。
    /// 与其赌线上到底哪个目录在，不如两个都认 —— 取第一个存在的；都不存在时按 Preferred 建，
    /// 保证「发版带上大写 Data」与「手工 scp 小写 data」两条运维路径都能用。
    /// </summary>
    public static string DataRoot(string contentRoot)
    {
        var preferred = Path.Combine(contentRoot, PreferredDataDirName);
        if (Directory.Exists(preferred)) return preferred;
        var legacy = Path.Combine(contentRoot, "data");
        return Directory.Exists(legacy) ? legacy : preferred;
    }

    /// <summary>题库根目录（所有 bankId 的父目录）。</summary>
    public static string BanksRoot(string contentRoot) => Path.Combine(DataRoot(contentRoot), "banks");

    /// <summary>题库目录；bankId 非法直接抛 —— 别让脏 ID 悄悄落到文件系统上。</summary>
    public static string BankDir(string contentRoot, string bankId)
    {
        if (!IsValidId(bankId))
            throw new ArgumentException($"非法的题库 ID：{bankId}", nameof(bankId));
        return Path.Combine(BanksRoot(contentRoot), bankId);
    }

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
