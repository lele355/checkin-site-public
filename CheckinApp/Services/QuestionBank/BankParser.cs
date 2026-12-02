using System.Text;
using System.Text.RegularExpressions;

namespace CheckinApp.Services.QuestionBank;

/// <summary>
/// 整理稿 Markdown → 题目模型（2026-12-02）。
///
/// 源稿是人手整理的，格式不统一，实测有三类麻烦：
///   1. 选择题选项有两种编号：①②③④ 与 A/B/C/D，甚至同一年的卷子混用；
///   2. 填空题的下划线有 15% 被 OCR 吞了（题干里直接写着答案）→ 只能降级成背诵卡；
///   3. 答案/解析行之后还会跟着多行正文（简答题的要点列表），必须和题干分开。
///
/// 这版比最早的 Node 原型（checkin-work/scripts/parse_bank_proto.js）多做两件事：
///   - 圈号/字母都用「递增序列」校验，避免把题干里的字母当成选项；
///   - 填空答案按 、，； 切分时保护括号内容，不会被「（原文 OCR 如此，疑为 10⁶ 转）」切成三段。
/// </summary>
public static class BankParser
{
    private const string Circled = "①②③④⑤⑥⑦⑧⑨⑩";

    private static readonly Dictionary<string, QType> SectionMap = new(StringComparer.Ordinal)
    {
        ["选择题"] = QType.Choice,
        ["填空题"] = QType.Blank,
        ["判断题"] = QType.Judge,
        ["简答题"] = QType.Essay,
    };

    private static readonly Regex YearRe = new(@"^##\s*(\d{4})\s*年", RegexOptions.Compiled);
    private static readonly Regex NoRe = new(@"^(\d+)\s*[．.、]\s*(.*)$", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex TextCircledRe = new(@"\\textcircled\s*\{?\s*([1-9])\s*\}?", RegexOptions.Compiled);
    private static readonly Regex BlankRe = new(@"_{2,}", RegexOptions.Compiled);
    private static readonly Regex SuggestRe = new(@"(?:题意为|后两空为|题意)[:：]\s*(.+)$", RegexOptions.Compiled);
    private static readonly Regex LetterStrictRe = new(@"(?<lead>[\n；;、:：])(?<ch>[A-D])(?=[^A-Za-z]|$)", RegexOptions.Compiled);
    private static readonly Regex LetterLooseRe = new(@"(?<ch>[A-D])(?=[^A-Za-z]|$)", RegexOptions.Compiled);

    public static BankParseResult Parse(string markdown)
    {
        var result = new BankParseResult();
        if (string.IsNullOrWhiteSpace(markdown)) return result;

        QType? section = null;
        var year = 0;
        ParsedQuestion? cur = null;

        var stemBody = new StringBuilder();
        var answerExtra = new StringBuilder();
        var explain = new StringBuilder();
        var stage = 0; // 0=题干 1=答案 2=解析

        void Flush()
        {
            if (cur is null) return;
            cur.Stem = Clean(stemBody.ToString());
            var extra = Clean(answerExtra.ToString());
            if (extra.Length > 0)
            {
                cur.AnswerRaw = string.IsNullOrWhiteSpace(cur.AnswerRaw)
                    ? extra
                    : cur.AnswerRaw.TrimEnd() + "\n" + extra;
            }
            cur.AnswerRaw = cur.AnswerRaw.Trim();
            cur.Explain = Clean(explain.ToString());
            Finalize(cur);
            result.Questions.Add(cur);

            cur = null;
            stemBody.Clear();
            answerExtra.Clear();
            explain.Clear();
            stage = 0;
        }

        foreach (var rawLine in markdown.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').TrimEnd();

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                Flush();
                var title = line[4..].Trim();
                var m = NoRe.Match(title);
                var no = 0;
                var rest = title;
                if (m.Success)
                {
                    int.TryParse(m.Groups[1].Value, out no);
                    rest = m.Groups[2].Value.Trim();
                }
                cur = new ParsedQuestion { Type = section ?? QType.Essay, Year = year, No = no };
                stemBody.AppendLine(rest);
                continue;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                Flush();
                var m = YearRe.Match(line);
                year = m.Success ? int.Parse(m.Groups[1].Value) : 0;
                continue;
            }

            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                Flush();
                var name = line[2..].Trim();
                section = SectionMap.TryGetValue(name, out var t) ? t : null;
                year = 0;
                continue;
            }

            if (cur is null) continue;

            // 说明块：年份注释直接跳过；但「据答案推读，题意为：……」是作者给的重建题干，要留下
            if (line.StartsWith('>'))
            {
                var sm = SuggestRe.Match(line);
                if (sm.Success)
                {
                    var sug = sm.Groups[1].Value.Trim().TrimEnd('。', '.');
                    if (sug.Contains("____")) cur.SuggestedStem = sug;
                }
                continue;
            }
            if (line == "---") continue;

            if (line.StartsWith("**答案：**", StringComparison.Ordinal))
            {
                cur.AnswerRaw = line[7..].Trim();
                stage = 1;
                continue;
            }
            if (line.StartsWith("**解析：**", StringComparison.Ordinal))
            {
                explain.AppendLine(line[7..].Trim());
                stage = 2;
                continue;
            }

            switch (stage)
            {
                case 0: stemBody.AppendLine(line); break;
                case 1: answerExtra.AppendLine(line); break;
                default: explain.AppendLine(line); break;
            }
        }

        Flush();
        result.Recount();
        return result;
    }

    // ---------------------------------------------------------------- 定型

    private static void Finalize(ParsedQuestion q)
    {
        q.Id = $"809-{(q.Type == QType.Choice ? "c" : q.Type == QType.Blank ? "b" : q.Type == QType.Judge ? "j" : "e")}-{q.Year}-{q.No}";

        // 填空且原题干没有空位时，改用引用块里作者推读的题干（2021 年那批）
        if (q.Type == QType.Blank
            && q.SuggestedStem.Length > 0
            && BlankRe.Matches(q.Stem).Count == 0)
        {
            q.Stem = q.SuggestedStem;
            q.Issues.Add("题干按原稿「据答案推读」重建");
        }

        switch (q.Type)
        {
            case QType.Choice: FinalizeChoice(q); break;
            case QType.Blank: FinalizeBlank(q); break;
            case QType.Judge: FinalizeJudge(q); break;
            default: FinalizeEssay(q); break;
        }

        if (string.IsNullOrWhiteSpace(q.Stem) && q.Type != QType.Essay)
        {
            q.Issues.Add("题干为空");
            q.Quality = "low";
        }
        if (q.Issues.Count > 0 && q.Quality != "low" && q.Issues.Any(i => i.Contains("未识别") || i.Contains("无空位")))
            q.Quality = "low";
    }

    private static void FinalizeChoice(ParsedQuestion q)
    {
        if (TryParseOptions(q.Stem, out var stem, out var options, out var style))
        {
            q.Stem = stem;
            q.Options.AddRange(options);
            q.AnswerIndex = ParseAnswerIndex(q.AnswerRaw, options.Count);
            if (q.AnswerIndex < 0)
            {
                q.Issues.Add($"答案「{Trim50(q.AnswerRaw)}」对不上选项");
                q.Quality = "low";
            }
        }
        else
        {
            q.Issues.Add("选项未识别");
            q.Quality = "low";
        }

        if (q.Options.Count > 0 && q.Options.Count < 3)
            q.Issues.Add($"只有 {q.Options.Count} 个选项（原卷可能如此）");
    }

    private static void FinalizeBlank(ParsedQuestion q)
    {
        q.BlankCount = BlankRe.Matches(q.Stem).Count;
        var parts = SplitAnswer(q.AnswerRaw);
        q.Blanks.AddRange(parts);

        if (q.BlankCount == 0)
        {
            q.ReciteOnly = true;
            q.Issues.Add("无空位标记（OCR 丢失）→ 背诵卡");
        }
        else if (parts.Count != q.BlankCount)
        {
            q.Issues.Add($"空 {q.BlankCount} 个，答案 {parts.Count} 段");
        }
    }

    private static void FinalizeJudge(ParsedQuestion q)
    {
        var a = q.AnswerRaw.Trim();
        if (a.StartsWith('对')) q.AnswerBool = true;
        else if (a.StartsWith('错') || a.StartsWith('×') || a.StartsWith('X') || a.StartsWith('x')) q.AnswerBool = false;
        else
        {
            q.AnswerBool = null;
            q.Issues.Add($"判断答案「{Trim50(a)}」无法识别");
            q.Quality = "low";
        }
    }

    private static void FinalizeEssay(ParsedQuestion q)
    {
        if (string.IsNullOrWhiteSpace(q.AnswerRaw))
        {
            q.Issues.Add("缺参考答案");
            q.Quality = "low";
        }
    }

    // ---------------------------------------------------------------- 选项

    /// <summary>
    /// 从「题干 + 选项」混排的文本里拆出选项。
    /// 圈号优先（①..），其次字母（A..）。两者都要求编号递增，防止把题干里的字母当选项。
    /// </summary>
    private static bool TryParseOptions(string text, out string stem, out List<string> options, out string style)
    {
        stem = text;
        options = [];
        style = "";

        var t = TextCircledRe.Replace(text, m => Circled[int.Parse(m.Groups[1].Value) - 1].ToString());
        t = t.Replace("**", "");
        t = t.Replace("$$", "\n").Replace("$", "");

        // ---- 圈号 ----
        var circled = new List<(int Pos, int Idx)>();
        for (var i = 0; i < t.Length; i++)
        {
            var idx = Circled.IndexOf(t[i]);
            if (idx >= 0) circled.Add((i, idx));
        }
        if (circled.Count >= 2)
        {
            var seq = LongestRun(circled);
            if (seq.Count >= 2)
            {
                stem = t[..seq[0].Pos].Trim().TrimEnd('；', ';', '、').Trim();
                options = Slice(t, seq);
                style = "circled";
                if (stem.Length > 0 && options.Count >= 2) return true;
            }
        }

        // ---- 字母（严格：前面必须是换行/分号）----
        var strict = CollectLetters(t, LetterStrictRe);
        var seqStrict = LongestRun(strict);
        if (seqStrict.Count >= 2)
        {
            var s = t[..seqStrict[0].Pos].Trim().TrimEnd('；', ';', '、', '　').Trim();
            var o = Slice(t, seqStrict);
            if (s.Length > 0 && o.Count >= 2)
            {
                stem = s; options = o; style = "letter";
                return true;
            }
        }

        // ---- 字母（宽松：允许空格分隔，但要求至少 3 个，降低误判）----
        var loose = CollectLetters(t, LetterLooseRe);
        var seqLoose = LongestRun(loose);
        if (seqLoose.Count >= 3)
        {
            var s = t[..seqLoose[0].Pos].Trim().TrimEnd('；', ';', '、', '　').Trim();
            var o = Slice(t, seqLoose);
            if (s.Length > 0 && o.Count >= 3)
            {
                stem = s; options = o; style = "letter-loose";
                return true;
            }
        }

        return false;
    }

    private static List<(int Pos, int Idx)> CollectLetters(string t, Regex re)
    {
        var list = new List<(int, int)>();
        foreach (Match m in re.Matches(t))
        {
            var ch = m.Groups["ch"].Value[0];
            var idx = "ABCD".IndexOf(ch);
            if (idx < 0) continue;
            var pos = m.Groups["ch"].Index;
            list.Add((pos, idx));
        }
        return list;
    }

    /// <summary>从候选里找最长的「0,1,2,3」递增序列（不要求连续出现）。</summary>
    private static List<(int Pos, int Idx)> LongestRun(List<(int Pos, int Idx)> cand)
    {
        var best = new List<(int, int)>();
        for (var s = 0; s < cand.Count; s++)
        {
            if (cand[s].Idx != 0) continue;   // 必须从 A / ① 开始
            var seq = new List<(int, int)> { cand[s] };
            var want = 1;
            for (var j = s + 1; j < cand.Count && want < 4; j++)
            {
                if (cand[j].Idx == want) { seq.Add(cand[j]); want++; }
            }
            if (seq.Count > best.Count) best = seq;
        }
        return best;
    }

    private static List<string> Slice(string t, List<(int Pos, int Idx)> seq)
    {
        var list = new List<string>();
        for (var k = 0; k < seq.Count; k++)
        {
            var start = seq[k].Pos + 1;
            var end = k + 1 < seq.Count ? seq[k + 1].Pos : t.Length;
            if (end <= start) continue;
            var seg = t[start..end].Trim()
                .TrimStart('、', '．', '。', '.', ':', '：', ')', '）', ' ')
                .TrimEnd('；', ';', '、', ':', '：', ' ')
                .Trim();
            seg = Regex.Replace(seg, @"\s+", " ");
            if (seg.Length > 0) list.Add(seg);
        }
        return list;
    }

    private static int ParseAnswerIndex(string answer, int optionCount)
    {
        if (optionCount <= 0) return -1;

        foreach (var ch in answer)
        {
            var i = Circled.IndexOf(ch);
            if (i >= 0) return i < optionCount ? i : -1;
        }

        var m = TextCircledRe.Match(answer);
        if (m.Success)
        {
            var n = int.Parse(m.Groups[1].Value) - 1;
            return n < optionCount ? n : -1;
        }

        var single = Regex.Match(answer, @"^\s*([A-D])\s*$");
        if (single.Success)
        {
            var n = "ABCD".IndexOf(single.Groups[1].Value[0]);
            return n < optionCount ? n : -1;
        }

        var any = Regex.Match(answer, @"(?:^|[^A-Za-z])([A-D])(?:[^A-Za-z]|$)");
        if (any.Success)
        {
            var n = "ABCD".IndexOf(any.Groups[1].Value[0]);
            return n < optionCount ? n : -1;
        }

        return -1;
    }

    // ---------------------------------------------------------------- 填空答案

    /// <summary>按 、，； 切分，但括号里的内容不切（「10转（原文 OCR 如此，疑为 10⁶ 转）」算一段）。</summary>
    private static List<string> SplitAnswer(string answer)
    {
        var list = new List<string>();
        var sb = new StringBuilder();
        var depth = 0;

        foreach (var ch in answer)
        {
            if (ch is '（' or '(') depth++;
            else if (ch is '）' or ')') depth = Math.Max(0, depth - 1);

            if (depth == 0 && ch is '、' or '，' or ',' or '；' or ';')
            {
                var seg = sb.ToString().Trim();
                if (seg.Length > 0) list.Add(seg);
                sb.Clear();
                continue;
            }
            sb.Append(ch);
        }

        var last = sb.ToString().Trim();
        if (last.Length > 0) list.Add(last);
        return list;
    }

    // ---------------------------------------------------------------- 杂项

    private static string Clean(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var lines = s.Split('\n').Select(l => l.TrimEnd()).ToList();
        var sb = new StringBuilder();
        var blank = 0;
        foreach (var l in lines)
        {
            if (l.Length == 0)
            {
                blank++;
                if (blank > 1) continue;
            }
            else blank = 0;
            sb.Append(l).Append('\n');
        }
        return sb.ToString().Trim();
    }

    private static string Trim50(string s) => s.Length <= 24 ? s : s[..24] + "…";

}
