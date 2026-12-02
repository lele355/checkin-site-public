using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace CheckinApp.Services.QuestionBank;

public sealed record BankBuildOptions(
    string BankId,
    string Title,
    string Subtitle,
    string Version,
    string Changelog,
    int MinAppVersion,
    string DownloadDir,
    string UrlPrefix = "/download/banks",
    DateTimeOffset? PublishedAt = null);

public sealed class BankBuildResult
{
    /// <summary>服务端版清单：比包内那份多出 sizeBytes / sha256 / url（zip 自身属性）。</summary>
    public BankManifest Manifest { get; set; } = new();

    public string ZipPath { get; set; } = "";
    public long ZipBytes { get; set; }
    public int QuestionCount { get; set; }
    public int LowQuality { get; set; }
}

/// <summary>
/// 打包与落盘（2026-12-02）。
///
/// 一个坑先说清楚：包内 manifest.json 里**不能**写 zip 自己的 sha256 —— 改 manifest 就改了 zip，
/// 改了 zip 又要重算 sha，死循环。所以两处各司其职：
///   - 包内 manifest：描述题目内容（含 questions.json 的 sha256），版本自证；
///   - API 响应：包内 manifest + zip 的 sizeBytes/sha256/url（服务端算好后补上）。
/// App 下载 → 用 API 给的 sha256 校验 zip → 解压 → 用包内 sha256 校验题目文件。
/// </summary>
public static class BankPublisher
{
    public static BankBuildResult Build(BankParseResult parsed, BankBuildOptions opt)
    {
        var questions = BankCompiler.Compile(parsed);
        var questionsJson = BankCompiler.ToJson(questions);
        var questionsSha = Sha256(Encoding.UTF8.GetBytes(questionsJson));

        var manifest = new BankManifest
        {
            BankId = opt.BankId,
            Title = opt.Title,
            Subtitle = opt.Subtitle,
            Version = opt.Version,
            PublishedAt = opt.PublishedAt ?? DateTimeOffset.UtcNow,
            QuestionCount = questions.Count,
            ByType = parsed.ByType.ToDictionary(k => QTypes.Key(k.Key), v => v.Value),
            Years = parsed.ByYear.Keys.ToList(),
            QuestionsSha256 = questionsSha,
            MinAppVersion = opt.MinAppVersion,
            Changelog = opt.Changelog,
        };

        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                WriteEntry(zip, "manifest.json", BankCompiler.ManifestToJson(manifest));
                WriteEntry(zip, "questions.json", questionsJson);
            }
            zipBytes = ms.ToArray();
        }

        var zipSha = Sha256(zipBytes);
        var fileName = $"{opt.BankId}-{opt.Version}.zip";

        Directory.CreateDirectory(opt.DownloadDir);
        var path = Path.Combine(opt.DownloadDir, fileName);
        File.WriteAllBytes(path, zipBytes);

        // 服务端版：补上 zip 的三项属性（与包内那份同一个对象，包已写完，所以只影响返回值）
        manifest.SizeBytes = zipBytes.Length;
        manifest.Sha256 = zipSha;
        manifest.Url = $"{opt.UrlPrefix.TrimEnd('/')}/{fileName}";

        return new BankBuildResult
        {
            Manifest = manifest,
            ZipPath = path,
            ZipBytes = zipBytes.Length,
            QuestionCount = questions.Count,
            LowQuality = parsed.LowQuality,
        };
    }

    /// <summary>只算不写盘：管理页「预览」用，避免每次预览都在 wwwroot 里留垃圾。</summary>
    public static (string Sha256, long Bytes) Preview(BankParseResult parsed)
    {
        var questions = BankCompiler.Compile(parsed);
        var bytes = Encoding.UTF8.GetBytes(BankCompiler.ToJson(questions));
        return (Sha256(bytes), bytes.Length);
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = DateTimeOffset.UtcNow;
        using var s = entry.Open();
        using var w = new StreamWriter(s, new UTF8Encoding(false));
        w.Write(content);
    }

    private static string Sha256(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>清理多余的历史包：保留 keep 个最新 version（按文件名里的版本号排序）。</summary>
    public static List<string> TrimOldPackages(string downloadDir, string bankId, int keep = 3)
    {
        var removed = new List<string>();
        if (!Directory.Exists(downloadDir)) return removed;

        var files = Directory.GetFiles(downloadDir, $"{bankId}-*.zip")
            .OrderByDescending(f => Path.GetFileNameWithoutExtension(f), StringComparer.Ordinal)
            .ToList();

        foreach (var f in files.Skip(keep))
        {
            try
            {
                File.Delete(f);
                removed.Add(Path.GetFileName(f));
            }
            catch
            {
                // 删不掉就留着，不影响发布
            }
        }
        return removed;
    }
}
