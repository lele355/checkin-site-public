using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CheckinApp.Services.QuestionBank;

/// <summary>题库包里的一道题（最终 JSON 结构，App 端 kotlinx.serialization 直接吃）。</summary>
public sealed class BankQuestionDto
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public int Year { get; set; }
    public int No { get; set; }
    public string Stem { get; set; } = "";

    /// <summary>仅选择题有。</summary>
    public List<string>? Options { get; set; }

    /// <summary>仅选择题有；答案下标从 0 起。</summary>
    public int? AnswerIndex { get; set; }

    /// <summary>仅填空题有：每空参考答案。</summary>
    public List<string>? Blanks { get; set; }
    public int? BlankCount { get; set; }

    /// <summary>仅判断题有。</summary>
    public bool? AnswerBool { get; set; }

    /// <summary>填空题 / 简答题的整段参考答案。</summary>
    public string? Answer { get; set; }

    public string? Explain { get; set; }

    /// <summary>填空但无空位标记 → App 按「背诵卡」渲染。</summary>
    public bool ReciteOnly { get; set; }

    /// <summary>是否计分。简答题固定 false（站主口径：只给答案不评分）。</summary>
    public bool Graded { get; set; } = true;

    /// <summary>ok / low。low = 题面 OCR 存疑，App 会提示。</summary>
    public string Quality { get; set; } = "ok";
}

/// <summary>题库包清单（包内 manifest.json，同时是 /api/v1/banks 的主体）。</summary>
public sealed class BankManifest
{
    public int Schema { get; set; } = 1;
    public string BankId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTimeOffset PublishedAt { get; set; }
    public int QuestionCount { get; set; }
    public Dictionary<string, int> ByType { get; set; } = [];
    public List<int> Years { get; set; } = [];

    /// <summary>questions.json 的 sha256（包内自证；zip 的 sha256 由服务端另外给）。</summary>
    public string QuestionsSha256 { get; set; } = "";

    // 下面三项是 zip 自身的属性，包内那份留空（null 不写到 JSON），
    // 由 API 在响应时补上 —— 否则「改 manifest 就改了 zip」会形成 sha 死循环。
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? Url { get; set; }
    public int MinAppVersion { get; set; }
    public string Changelog { get; set; } = "";
}

/// <summary>
/// 解析结果 → 可下发 JSON（2026-12-02）。
///
/// 这一层只做三件事：
///   1. LaTeX → Unicode 纯文本（题库里 262 处公式全是简单形态，实测无 \begin 环境）；
///   2. 填 graded / reciteOnly / quality 这些**行为字段**，让 App 端不用按题型写死分支；
///   3. 输出稳定顺序的 JSON（年份 → 题号），方便 diff 两个版本。
/// </summary>
public static class BankCompiler
{
    public static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static List<BankQuestionDto> Compile(BankParseResult parsed)
    {
        var list = new List<BankQuestionDto>(parsed.Questions.Count);

        foreach (var q in parsed.Questions.OrderBy(x => x.Year).ThenBy(x => TypeOrder(x.Type)).ThenBy(x => x.No))
        {
            var dto = new BankQuestionDto
            {
                Id = q.Id,
                Type = QTypes.Key(q.Type),
                Year = q.Year,
                No = q.No,
                Stem = LatexText.ToPlain(q.Stem),
                Quality = q.Quality,
                Graded = q.Type != QType.Essay,
                Explain = string.IsNullOrWhiteSpace(q.Explain) ? null : LatexText.ToPlain(q.Explain),
            };

            switch (q.Type)
            {
                case QType.Choice:
                    dto.Options = q.Options.Select(LatexText.ToPlain).ToList();
                    dto.AnswerIndex = q.AnswerIndex >= 0 ? q.AnswerIndex : null;
                    break;

                case QType.Blank:
                    dto.BlankCount = q.BlankCount;
                    dto.Blanks = q.Blanks.Select(LatexText.ToPlain).ToList();
                    dto.ReciteOnly = q.ReciteOnly;
                    dto.Answer = LatexText.ToPlain(q.AnswerRaw);
                    break;

                case QType.Judge:
                    dto.AnswerBool = q.AnswerBool;
                    dto.Answer = q.AnswerRaw.Trim();
                    break;

                default:
                    dto.Answer = LatexText.ToPlain(q.AnswerRaw);
                    dto.Graded = false;   // 简答只给答案，不评分
                    break;
            }

            list.Add(dto);
        }

        return list;
    }

    private static int TypeOrder(QType t) => t switch
    {
        QType.Choice => 0,
        QType.Blank => 1,
        QType.Judge => 2,
        _ => 3,
    };

    public static string ToJson(List<BankQuestionDto> questions)
        => JsonSerializer.Serialize(questions, JsonOpts);

    public static string ManifestToJson(BankManifest m)
        => JsonSerializer.Serialize(m, JsonOpts);
}

/// <summary>
/// LaTeX 子集 → Unicode 纯文本。
///
/// 覆盖实测出现的全部形态：上下标、\frac、\sqrt、\underline、\mathrm/\text、希腊字母与常用符号。
/// 转换失败时**不丢信息**，退化成 `_x` / `^x` / `a/b` 这类可读写法，而不是留一串反斜杠。
/// </summary>
public static class LatexText
{
    private const string SupChars = "⁰¹²³⁴⁵⁶⁷⁸⁹⁺⁻⁼⁽⁾ⁿⁱ";
    private static readonly Dictionary<char, char> Sup = Build("0123456789+-=()ni", SupChars);

    private const string SubChars = "₀₁₂₃₄₅₆₇₈₉₊₋₌₍₎ₐₑₕᵢⱼₖₗₘₙₒₚᵣₛₜᵤᵥₓ";
    private static readonly Dictionary<char, char> Sub = Build("0123456789+-=()aehijklmnoprstuvx", SubChars);

    private static Dictionary<char, char> Build(string from, string to)
    {
        var d = new Dictionary<char, char>();
        for (var i = 0; i < from.Length && i < to.Length; i++) d[from[i]] = to[i];
        return d;
    }

    /// <summary>符号表：长命令必须排在短命令前面（\leq 先于 \le）。</summary>
    private static readonly (string From, string To)[] Symbols =
    [
        ("\\Longleftrightarrow", "⇔"), ("\\longrightarrow", "→"), ("\\rightarrow", "→"),
        ("\\Rightarrow", "⇒"), ("\\leftrightarrow", "↔"), ("\\approx", "≈"), ("\\equiv", "≡"),
        ("\\leqslant", "≤"), ("\\geqslant", "≥"), ("\\leq", "≤"), ("\\geq", "≥"),
        ("\\neq", "≠"), ("\\pm", "±"), ("\\mp", "∓"), ("\\times", "×"), ("\\div", "÷"),
        ("\\cdot", "·"), ("\\circ", "°"), ("\\infty", "∞"), ("\\degree", "°"),
        ("\\varepsilon", "ε"), ("\\epsilon", "ε"), ("\\alpha", "α"), ("\\beta", "β"),
        ("\\gamma", "γ"), ("\\delta", "δ"), ("\\zeta", "ζ"), ("\\eta", "η"),
        ("\\theta", "θ"), ("\\lambda", "λ"), ("\\mu", "μ"), ("\\nu", "ν"),
        ("\\xi", "ξ"), ("\\pi", "π"), ("\\rho", "ρ"), ("\\sigma", "σ"),
        ("\\tau", "τ"), ("\\phi", "φ"), ("\\varphi", "φ"), ("\\chi", "χ"),
        ("\\psi", "ψ"), ("\\omega", "ω"), ("\\Sigma", "Σ"), ("\\Delta", "Δ"),
        ("\\Omega", "Ω"), ("\\Gamma", "Γ"), ("\\Theta", "Θ"), ("\\Lambda", "Λ"),
        ("\\sum", "∑"), ("\\int", "∫"), ("\\partial", "∂"),
        ("\\quad", "  "), ("\\,", " "), ("\\;", " "), ("\\ ", " "),
        ("\\left", ""), ("\\right", ""), ("\\limits", ""),
    ];

    private static readonly Regex FracRe = new(@"\\frac\s*\{((?:[^{}]|\{[^{}]*\})*)\}\s*\{((?:[^{}]|\{[^{}]*\})*)\}", RegexOptions.Compiled);
    private static readonly Regex SqrtRe = new(@"\\sqrt\s*(?:\[[^\]]*\])?\s*\{([^{}]*)\}", RegexOptions.Compiled);
    private static readonly Regex WrapRe = new(@"\\(?:mathrm|mathbf|mathit|text|textrm|mbox|underline|overline|bar|hat|vec)\s*\{([^{}]*)\}", RegexOptions.Compiled);
    private static readonly Regex SupRe = new(@"\^\s*(?:\{([^{}]*)\}|(\S))", RegexOptions.Compiled);
    private static readonly Regex SubRe = new(@"(?<!_)_(?!_)\s*(?:\{([^{}]*)\}|(\S))", RegexOptions.Compiled);
    private static readonly Regex CmdRe = new(@"\\[a-zA-Z]+", RegexOptions.Compiled);
    private static readonly Regex SpacesRe = new(@"[ \t]{2,}", RegexOptions.Compiled);

    public static string ToPlain(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";

        var t = s.Replace("$$", " ").Replace("$", "");

        // ^{\circ} 必须在通用上下标之前处理，否则会变成 ^°
        t = Regex.Replace(t, @"\^\s*\{\s*\\circ\s*\}", "°");

        // 多轮收敛：rac 的参数里常常嵌着上下标（rac{F_{0}}{2}），
        // 一轮处理不完 —— 上一版就是因为只跑一遍，rac 匹配失败后被当成残命令删掉，
        // 结果「F₀/2」变成了「F₀2」。这里跑到不再变化为止。
        for (var round = 0; round < 5; round++)
        {
            var before = t;
            t = SqrtRe.Replace(t, m => Sqrt(m.Groups[1].Value));
            t = FracRe.Replace(t, m => Frac(m.Groups[1].Value, m.Groups[2].Value));
            t = WrapRe.Replace(t, m => m.Groups[1].Value);
            t = SupRe.Replace(t, m =>
            {
                var body = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                return Script(body, true) ?? "^" + body.Trim();
            });
            t = SubRe.Replace(t, m =>
            {
                var body = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                return Script(body, false) ?? "_" + body.Trim();
            });
            if (t == before) break;
        }

        foreach (var (from, to) in Symbols)
            t = t.Replace(from, to, StringComparison.Ordinal);

        t = CmdRe.Replace(t, "");              // 兜底：删掉没认出来的命令名
        t = t.Replace("{", "").Replace("}", "");
        t = SpacesRe.Replace(t, " ");
        return t.Trim();
    }

    private static string Sqrt(string inner)
    {
        var x = ScriptsOnly(inner.Trim());
        if (x.Length <= 1) return "√" + x;
        var complex = x.Contains('+') || x.Contains('-') || x.Contains(' ');
        return complex ? "√(" + x + ")" : "√" + x;
    }

    private static string Frac(string a, string b)
    {
        a = ScriptsOnly(a.Trim());
        b = ScriptsOnly(b.Trim());
        if (a.Length == 0 || b.Length == 0) return a + b;
        if (a.Any(c => c is '+' or '-' || c == ' ')) a = "(" + a + ")";
        if (b.Any(c => c is '+' or '-' || c == ' ')) b = "(" + b + ")";
        return a + "/" + b;
    }

    /// <summary>只把上下标转掉，其余原样（给 \frac 的参数用，避免嵌套时反复往返）。</summary>
    private static string ScriptsOnly(string s)
    {
        s = SupRe.Replace(s, m =>
        {
            var body = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return Script(body, true) ?? "^" + body.Trim();
        });
        s = SubRe.Replace(s, m =>
        {
            var body = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            return Script(body, false) ?? "_" + body.Trim();
        });
        return s;
    }

    private static string? Script(string body, bool sup)
    {
        if (body.Length == 0) return null;

        // 一致性优先：只要出现字母，就整体走 `_x` / `^x` 写法。
        // 否则会出现「K_AKᵥKₐK_β」这种一眼看过去半上半不上的混排 ——
        // Unicode 下标字母只有 a e h i j k l m n o p r s t u v x 这几个，
        // A/B/V/b 天生没有对应字符，逐个映射必然割裂。
        foreach (var c in body)
            if (c is >= 'a' and <= 'z' || c is >= 'A' and <= 'Z') return null;

        var map = sup ? Sup : Sub;
        var sb = new StringBuilder();
        foreach (var c in body)
        {
            if (map.TryGetValue(c, out var m)) sb.Append(m);
            else return null;
        }
        return sb.Length == 0 ? null : sb.ToString();
    }
}
