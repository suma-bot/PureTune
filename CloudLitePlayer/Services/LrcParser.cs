using System.Text;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public static partial class LrcParser
{
    [GeneratedRegex(@"\[(\d{1,2}):(\d{2})(?:[\.:](\d{1,3}))?\]")]
    private static partial Regex TimestampRegex();

    [GeneratedRegex(@"^\[(\d+),(\d+)\](.*)$")]
    private static partial Regex YrcLineRegex();

    [GeneratedRegex(@"\((\d+),(\d+),\d+\)([^\(]*)")]
    private static partial Regex YrcWordRegex();

    [GeneratedRegex(@"([^\(]+)\((\d+),(\d+)\)")]
    private static partial Regex SuffixWordRegex();

    public static List<LyricLine> Parse(string? lrc, string? tlyric = null, string? romalrc = null, string? yrc = null)
    {
        var yrcLines = ParseYrc(string.IsNullOrWhiteSpace(yrc) && lrc?.Contains("]") == true && lrc.Contains('(') ? lrc : yrc);
        var transEntries = ParseSingle(tlyric, isAuxiliary: true);
        var romaEntries = ParseSingle(romalrc, isAuxiliary: true);

        if (yrcLines.Any(line => line.HasTimedWords))
        {
            // 部分网易云歌曲的作词/作曲/编曲等头部信息只存在于 lrc 中而不在 yrc 中：
            // 将 lrc 里早于首句 YRC 演唱时间且未重复的头部元信息行自动补齐到顶部
            var firstSungYrc = yrcLines.FirstOrDefault(l => l.Words.Count > 0);
            if (firstSungYrc != null && !string.IsNullOrWhiteSpace(lrc))
            {
                var lrcEntries = ParseSingle(lrc, isAuxiliary: false);
                var existingTexts = new HashSet<string>(
                    yrcLines.Where(l => l.Time <= firstSungYrc.Time).Select(l => l.Text),
                    StringComparer.OrdinalIgnoreCase);

                var leadingCredits = new List<LyricLine>();
                foreach (var (time, text) in lrcEntries)
                {
                    if (time >= firstSungYrc.Time)
                        break;
                    if (!existingTexts.Add(text))
                        continue;
                    leadingCredits.Add(new LyricLine
                    {
                        Time = time,
                        Duration = TimeSpan.FromMilliseconds(2000),
                        Text = text,
                        Words = []
                    });
                }

                if (leadingCredits.Count > 0)
                {
                    yrcLines.InsertRange(0, leadingCredits);
                    yrcLines.Sort((a, b) => a.Time.CompareTo(b.Time));
                }
            }

            int tCursor = 0;
            int rCursor = 0;
            foreach (var line in yrcLines)
            {
                line.Translation = MatchAuxiliaryLine(transEntries, ref tCursor, line.Time);
                line.Romaji = MatchAuxiliaryLine(romaEntries, ref rCursor, line.Time);
            }
            return yrcLines;
        }

        var mainEntries = ParseSingle(lrc, isAuxiliary: false);
        if (mainEntries.Count == 0)
            return [];

        var result = new List<LyricLine>(mainEntries.Count);

        // 三个列表均已按时间升序排列，用双指针 O(N + M) 零分配匹配译文与音译（罗马音/粤拼/韩语注音等）
        int transCursor = 0;
        int romaCursor = 0;

        for (int i = 0; i < mainEntries.Count; i++)
        {
            var (time, text) = mainEntries[i];
            string translation = MatchAuxiliaryLine(transEntries, ref transCursor, time);
            string romaji = MatchAuxiliaryLine(romaEntries, ref romaCursor, time);

            double durMs = (i + 1 < mainEntries.Count)
                ? Math.Clamp((mainEntries[i + 1].Time - time).TotalMilliseconds, 1000.0, 8500.0)
                : 4500.0;
            var duration = TimeSpan.FromMilliseconds(durMs);

            result.Add(new LyricLine
            {
                Time = time,
                Duration = duration,
                Text = text,
                Words = BuildFallbackWords(time, duration, text),
                Translation = translation,
                Romaji = romaji
            });
        }

        return result;
    }

    private static string RemoveTimestamps(string line, MatchCollection matches)
    {
        int end = 0;
        StringBuilder? text = null;
        for (int i = 0; i < matches.Count; i++)
        {
            Match match = matches[i];
            if (match.Index > end)
            {
                text ??= new StringBuilder(line.Length);
                text.Append(line, end, match.Index - end);
            }
            end = match.Index + match.Length;
        }
        // The usual [time][time]text form needs only one string allocation.
        if (text == null)
            return line.AsSpan(end).Trim().ToString();
        text.Append(line, end, line.Length - end);
        return text.ToString().Trim();
    }

    private static List<LyricLine> ParseYrc(string? yrc)
    {
        var list = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(yrc))
            return list;

        var lines = yrc.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in lines)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
                continue;

            // 网易云 YRC 开头的作词/作曲/编曲/制作人等元信息行格式为 {"t":0,"c":[{"tx":"作词: "},{"tx":"xxx"}]}
            if (trimmed[0] == '{')
            {
                if (TryParseYrcCreditJson(trimmed, out var creditLine))
                    list.Add(creditLine);
                continue;
            }

            var lm = YrcLineRegex().Match(trimmed);
            if (!lm.Success)
                continue;

            if (!long.TryParse(lm.Groups[1].ValueSpan, out long lineStartMs) ||
                !long.TryParse(lm.Groups[2].ValueSpan, out long lineDurMs))
                continue;

            var body = lm.Groups[3].Value;
            var wordMatches = YrcWordRegex().Matches(body);
            bool suffix = wordMatches.Count == 0;
            if (suffix) wordMatches = SuffixWordRegex().Matches(body);
            if (wordMatches.Count == 0) continue;

            var words = new List<LyricWord>(wordMatches.Count);
            var sb = new System.Text.StringBuilder(body.Length);
            foreach (Match wm in wordMatches)
            {
                if (!long.TryParse(wm.Groups[suffix ? 2 : 1].ValueSpan, out long wStartMs) ||
                    !long.TryParse(wm.Groups[suffix ? 3 : 2].ValueSpan, out long wDurMs))
                    continue;
                string wText = wm.Groups[suffix ? 1 : 3].Value;
                if (wText.Length == 0)
                    continue;
                sb.Append(wText);
                words.Add(new LyricWord
                {
                    Start = TimeSpan.FromMilliseconds(wStartMs),
                    Duration = TimeSpan.FromMilliseconds(Math.Max(60, wDurMs)),
                    Text = wText
                });
            }

            string fullText = sb.ToString().Trim();
            if (string.IsNullOrEmpty(fullText) || words.Count == 0)
                continue;

            list.Add(new LyricLine
            {
                Time = TimeSpan.FromMilliseconds(lineStartMs),
                Duration = TimeSpan.FromMilliseconds(Math.Max(300, lineDurMs)),
                Text = fullText,
                HasTimedWords = true,
                Words = words
            });
        }

        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    private static bool TryParseYrcCreditJson(string jsonLine, out LyricLine line)
    {
        line = null!;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("t", out var tEl) || !root.TryGetProperty("c", out var cEl) || cEl.ValueKind != System.Text.Json.JsonValueKind.Array)
                return false;

            long ms = tEl.ValueKind == System.Text.Json.JsonValueKind.Number ? tEl.GetInt64() : 0;
            var sb = new System.Text.StringBuilder();
            foreach (var item in cEl.EnumerateArray())
            {
                if (item.TryGetProperty("tx", out var txEl))
                    sb.Append(txEl.GetString());
            }

            string text = sb.ToString().Trim();
            if (string.IsNullOrEmpty(text))
                return false;

            line = new LyricLine
            {
                Time = TimeSpan.FromMilliseconds(Math.Max(0, ms)),
                Duration = TimeSpan.FromMilliseconds(2000),
                Text = text,
                Words = []
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>无 YRC 逐字时间轴时（普通 LRC / QQ / 本地歌词），按词/字权重生成丝滑逐词时间轴。</summary>
    private static List<LyricWord> BuildFallbackWords(TimeSpan lineStart, TimeSpan lineDuration, string text)
    {
        var tokens = new List<string>();
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (IsAsciiWordChar(c))
            {
                int start = i;
                while (i < text.Length && IsAsciiWordChar(text[i])) i++;
                while (i < text.Length && text[i] == ' ') i++;
                tokens.Add(text[start..i]);
            }
            else
            {
                int start = i;
                i++;
                while (i < text.Length && text[i] == ' ') i++;
                tokens.Add(text[start..i]);
            }
        }

        if (tokens.Count == 0)
            return [];

        // 留出末尾 12% 余韵时间，让整行在唱完前自然点亮完毕
        double activeMs = Math.Max(400.0, lineDuration.TotalMilliseconds * 0.88);
        double totalWeight = 0;
        var weights = new double[tokens.Count];
        for (int k = 0; k < tokens.Count; k++)
        {
            string tk = tokens[k].Trim();
            double w = tk.Length == 0 ? 0.35 : (IsAsciiWordChar(tk[0]) ? Math.Max(1.0, tk.Length * 0.45) : 1.0);
            weights[k] = w;
            totalWeight += w;
        }

        var words = new List<LyricWord>(tokens.Count);
        double cursorMs = lineStart.TotalMilliseconds;
        for (int k = 0; k < tokens.Count; k++)
        {
            double wMs = Math.Max(60.0, activeMs * (weights[k] / Math.Max(0.1, totalWeight)));
            words.Add(new LyricWord
            {
                Start = TimeSpan.FromMilliseconds(cursorMs),
                Duration = TimeSpan.FromMilliseconds(wMs),
                Text = tokens[k]
            });
            cursorMs += wMs;
        }
        return words;
    }

    private static bool IsAsciiWordChar(char c)
        => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '\'' || c == '-';

    private static string MatchAuxiliaryLine(List<(TimeSpan Time, string Text)> entries, ref int cursor, TimeSpan time)
    {
        int count = entries.Count;
        if (count == 0)
            return string.Empty;

        while (cursor < count && (time - entries[cursor].Time).TotalMilliseconds > 400)
            cursor++;

        int bestIdx = -1;
        double bestDiff = 400.001;
        for (int j = cursor; j < count; j++)
        {
            double diff = Math.Abs((entries[j].Time - time).TotalMilliseconds);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                bestIdx = j;
            }
            else if ((entries[j].Time - time).TotalMilliseconds > 400)
            {
                break;
            }
        }

        return bestIdx >= 0 && !string.IsNullOrWhiteSpace(entries[bestIdx].Text)
            ? entries[bestIdx].Text
            : string.Empty;
    }

    private static List<(TimeSpan Time, string Text)> ParseSingle(string? raw, bool isAuxiliary)
    {
        var list = new List<(TimeSpan, string)>();
        if (string.IsNullOrWhiteSpace(raw))
            return list;

        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (!isAuxiliary && trimmed.Length > 0 && trimmed[0] == '{')
            {
                if (TryParseYrcCreditJson(trimmed, out var credit))
                    list.Add((credit.Time, credit.Text));
                continue;
            }

            var matches = TimestampRegex().Matches(line);
            if (matches.Count == 0)
                continue;

            var text = RemoveTimestamps(line, matches);
            if (string.IsNullOrEmpty(text))
                continue;

            // QQ / 网易云译文与音译里常用 "//" 占空行（如词曲信息行），过滤掉避免显示无意义的 "//"
            if (isAuxiliary && (text == "//" || text == "/"))
                continue;

            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].ValueSpan);
                int sec = int.Parse(m.Groups[2].ValueSpan);
                int ms = 0;
                if (m.Groups[3].Success)
                {
                    var frac = m.Groups[3].ValueSpan;
                    ms = frac.Length switch
                    {
                        1 => int.Parse(frac) * 100,
                        2 => int.Parse(frac) * 10,
                        _ => int.Parse(frac[..3])
                    };
                }
                list.Add((new TimeSpan(0, 0, min, sec, ms), text));
            }
        }

        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list;
    }
}
