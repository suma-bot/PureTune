using System.Text;
using System.Text.RegularExpressions;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public static partial class LrcParser
{
    [GeneratedRegex(@"\[(\d{1,2}):(\d{2})(?:[\.:](\d{1,3}))?\]")]
    private static partial Regex TimestampRegex();

    public static List<LyricLine> Parse(string? lrc, string? tlyric = null)
    {
        var mainEntries = ParseSingle(lrc, isTranslation: false);
        if (mainEntries.Count == 0)
            return [];

        var transEntries = ParseSingle(tlyric, isTranslation: true);
        var result = new List<LyricLine>(mainEntries.Count);

        // Sorted inputs: visit each translation once, even for dense/duplicate timestamps.
        // previousGroup keeps the FIRST entry at that time: equal distances retain the
        // earlier timestamp and duplicate ties retain List.Sort's original choice.
        int transCursor = 0;
        int previousGroup = -1;
        int transCount = transEntries.Count;

        foreach (var (time, text) in mainEntries)
        {
            string translation = string.Empty;
            if (transCount > 0)
            {
                while (transCursor < transCount && transEntries[transCursor].Time < time)
                {
                    if (previousGroup < 0 || transEntries[previousGroup].Time != transEntries[transCursor].Time)
                        previousGroup = transCursor;
                    transCursor++;
                }

                int bestIdx = -1;
                long bestDiff = 400 * TimeSpan.TicksPerMillisecond + 1;
                if (previousGroup >= 0)
                {
                    long diff = time.Ticks - transEntries[previousGroup].Time.Ticks;
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        bestIdx = previousGroup;
                    }
                }
                if (transCursor < transCount && transEntries[transCursor].Time.Ticks - time.Ticks < bestDiff)
                    bestIdx = transCursor;

                if (bestIdx >= 0 && !string.IsNullOrWhiteSpace(transEntries[bestIdx].Text))
                    translation = transEntries[bestIdx].Text;
            }

            result.Add(new LyricLine
            {
                Time = time,
                Text = text,
                Translation = translation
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

    private static List<(TimeSpan Time, string Text)> ParseSingle(string? raw, bool isTranslation)
    {
        var list = new List<(TimeSpan, string)>();
        if (string.IsNullOrWhiteSpace(raw))
            return list;

        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            var matches = TimestampRegex().Matches(line);
            if (matches.Count == 0)
                continue;

            var text = RemoveTimestamps(line, matches);
            if (string.IsNullOrEmpty(text))
                continue;

            // QQ 音乐译文里常用 "//" 占空行（如词曲信息行），过滤掉避免显示无意义的 "//"
            if (isTranslation && (text == "//" || text == "/"))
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
