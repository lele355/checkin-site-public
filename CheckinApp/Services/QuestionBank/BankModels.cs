namespace CheckinApp.Services.QuestionBank;

/// <summary>
/// 刷题模块的题库模型（2026-12-02）。
///
/// 这一组类刻意不依赖站点任何东西（不用 EF、不用 SiteClock、不读配置），
/// 原因是它们要能被 checkin-work/tools/BankBuild 那个离线控制台项目直接链接编译 ——
/// 站长可以在本地先跑出包看一眼，再决定要不要在管理页发布。
/// </summary>
public enum QType
{
    Choice,
    Blank,
    Judge,
    Essay,
}

public static class QTypes
{
    /// <summary>JSON / 接口里的键名。</summary>
    public static string Key(QType t) => t switch
    {
        QType.Choice => "choice",
        QType.Blank => "blank",
        QType.Judge => "judge",
        _ => "essay",
    };

    public static string Label(QType t) => t switch
    {
        QType.Choice => "选择题",
        QType.Blank => "填空题",
        QType.Judge => "判断题",
        _ => "简答题",
    };

    public static QType Parse(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "choice" or "select" or "xuanze" => QType.Choice,
        "blank" or "fill" or "tiankong" => QType.Blank,
        "judge" or "panduan" => QType.Judge,
        _ => QType.Essay,
    };
}

/// <summary>解析中间态：一道题在「从 md 抠出来」时的样子，还没做公式转换。</summary>
public sealed class ParsedQuestion
{
    public string Id { get; set; } = "";
    public QType Type { get; set; }
    public int Year { get; set; }
    public int No { get; set; }

    /// <summary>题干（选择题为除选项外的部分；填空/判断/简答为整段）。</summary>
    public string Stem { get; set; } = "";

    /// <summary>选择题选项（已去掉 ①②③④ / A B C D 前缀）。</summary>
    public List<string> Options { get; } = [];

    /// <summary>答案下标（从 0 起）；-1 = 没解析出来。</summary>
    public int AnswerIndex { get; set; } = -1;

    public string AnswerRaw { get; set; } = "";
    public bool? AnswerBool { get; set; }

    /// <summary>填空题每空的参考答案（按 、，； 切分，括号内不切）。</summary>
    public List<string> Blanks { get; } = [];

    public int BlankCount { get; set; }

    /// <summary>填空但 OCR 丢了空位 → 只能当背诵卡（题干里就写着答案）。</summary>
    public bool ReciteOnly { get; set; }

    /// <summary>
    /// 原稿在引用块里写的「据答案推读，题意为：……____」。
    /// 2021 年那批题 OCR 严重失真，作者已经把带空位的题干写在说明里了，直接用它比手工补更可靠。
    /// </summary>
    public string SuggestedStem { get; set; } = "";

    public string Explain { get; set; } = "";

    /// <summary>ok / low。low = 解析器没把握，App 端会提示「题面 OCR 存疑」。</summary>
    public string Quality { get; set; } = "ok";

    public List<string> Issues { get; } = [];
}

public sealed class BankParseResult
{
    public List<ParsedQuestion> Questions { get; } = [];

    public Dictionary<QType, int> ByType { get; } = [];

    /// <summary>年份 → 题数（升序）。</summary>
    public SortedDictionary<int, int> ByYear { get; } = [];

    public int Total => Questions.Count;

    public int LowQuality => Questions.Count(q => q.Quality == "low");

    public int Unstructured => Questions.Count(q => q.Type == QType.Choice && q.Options.Count < 2);

    public void Recount()
    {
        ByType.Clear();
        ByYear.Clear();
        foreach (var q in Questions)
        {
            ByType[q.Type] = ByType.TryGetValue(q.Type, out var n) ? n + 1 : 1;
            if (q.Year > 0) ByYear[q.Year] = ByYear.TryGetValue(q.Year, out var y) ? y + 1 : 1;
        }
    }
}
