using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
using LyricsChecks;

internal static class Program
{
    private static long _sink;
    private static int _assertions;
    private const int Rounds = 9;

    private static void Assert(bool condition, string message)
    {
        _assertions++;
        if (!condition) throw new Exception(message);
    }

    private static List<LyricLine> Lines(int count, int spacingMs) => Enumerable.Range(0, count)
        .Select(i => new LyricLine { Time = TimeSpan.FromMilliseconds((long)i * spacingMs), Text = $"line-{i}" }).ToList();

    private static void EqualLyrics(List<LyricLine> expected, List<LyricLine> actual, string name)
    {
        Assert(expected.Count == actual.Count, $"{name}: count");
        for (int i = 0; i < expected.Count; i++)
        {
            Assert(expected[i].Time == actual[i].Time, $"{name}: time {i}");
            Assert(expected[i].Text == actual[i].Text, $"{name}: text {i}");
            Assert(expected[i].Translation == actual[i].Translation, $"{name}: translation {i}");
        }
    }

    private static void CheckParser(string? main, string? trans, string name)
    {
        List<LyricLine>? expected = null;
        Exception? baselineError = null;
        try { expected = BaselineLrcParser.Parse(main, trans); }
        catch (Exception ex) { baselineError = ex; }
        if (baselineError != null)
        {
            Exception? actualError = null;
            try { LrcParser.Parse(main, trans); } catch (Exception ex) { actualError = ex; }
            Assert(actualError?.GetType() == baselineError.GetType(), name + ": exception equivalence");
        }
        else EqualLyrics(expected!, LrcParser.Parse(main, trans), name);
    }

    private static string Stamp(int ms) => $"[{ms / 60000:00}:{ms / 1000 % 60:00}.{ms % 1000:000}]";

    private static void Correctness()
    {
        CheckParser(null, null, "null");
        CheckParser(" \r\n", "[00:01]translation only", "empty main");
        CheckParser("[00:01.1][00:02:12]  words [00:03.123] more \r\n[00:99] seconds overflow\n[99:59.999]max\n[00:02] /\n[00:03] //",
            "[00:01.1] /\n[00:02.12] //\n[00:03.123] translated\n[00:99]overflow translated", "tags and normalization");
        CheckParser("[00:01.000]a\n[00:01.000]b\n[00:01.400]c\n[00:01.800]d",
            "[00:00.600]left boundary\n[00:01.400]right tie\n[00:01.400]duplicate\n[00:02.201]outside", "tie and 400ms");
        CheckParser("[00:01]   \ntext[00:02]suffix\n[00:02]before[00:03]after\n[100:00]invalid\n[01:2]invalid\n[00:00.1234]invalid", null, "non-prefix and malformed");
        CheckParser("[٠١:٠٢]unicode", null, "regex digit parsing behavior");
        var random = new Random(41377);
        for (int test = 0; test < 400; test++)
        {
            var main = new StringBuilder();
            var trans = new StringBuilder();
            for (int i = 0; i < 80; i++)
            {
                int time = random.Next(0, 200) * 10;
                main.Append(Stamp(time)).Append(i % 7 == 0 ? Stamp(time + 30) : "").Append(" main ").Append(i).Append('\n');
                trans.Append(Stamp(random.Next(0, 200) * 10)).Append(i % 9 == 0 ? " //" : " trans " + i).Append('\n');
            }
            CheckParser(main.ToString(), trans.ToString(), "seeded fuzz " + test);
        }
        // Explicit expectations pin the baseline's tie policy rather than merely comparing it.
        var tie = LrcParser.Parse("[00:01]main", "[00:00.600]past\n[00:01.400]future");
        Assert(tie[0].Translation == "past", "equal distance chooses earlier time");
        Assert(LrcParser.Parse("[00:01]main", "[00:01.401]outside")[0].Translation == "", "401ms rejected");
        Assert(LrcParser.Parse("[00:01]main", "[00:01.400]edge")[0].Translation == "edge", "400ms included");
        var duplicates = string.Concat(Enumerable.Range(0, 4000).Select(i => "[00:01.000]dup-" + i + "\n"));
        CheckParser(duplicates, duplicates, "4000 duplicate timestamps");
        foreach (int count in new[] { 0, 1, 2, 300, 10000 })
        {
            var lines = Lines(count, 10);
            if (count > 2) lines[1].Time = lines[0].Time;
            int hint = -1;
            var positions = Enumerable.Range(-15, 40).Select(i => TimeSpan.FromMilliseconds(i * 10))
                .Concat(new[] { TimeSpan.FromDays(1), TimeSpan.Zero, TimeSpan.FromMilliseconds(-120), TimeSpan.MinValue })
                .Concat(Enumerable.Range(0, 3000).Select(_ => TimeSpan.FromMilliseconds(random.Next(-500, 150000))));
            foreach (var pos in positions)
            {
                int expected = BaselineTimeline.Find(lines, pos);
                int actual = LyricTimeline.FindActiveIndex(lines, pos, hint);
                Assert(actual == expected, $"lookup count={count} pos={pos} hint={hint}");
                Assert(LyricTimeline.FindActiveIndex(lines, pos, int.MaxValue) == expected, "invalid hint");
                Assert(LyricTimeline.FindActiveIndex(lines, pos, int.MinValue) == expected, "negative hint");
                hint = actual;
            }
            Assert(LyricTimeline.FindActiveIndex(lines, TimeSpan.MaxValue, hint) == count - 1, "max position saturates");
        }
        var leadBoundary = new List<LyricLine> { new() { Time = TimeSpan.FromSeconds(1) }, new() { Time = TimeSpan.FromSeconds(1) } };
        foreach (long ticks in new[] { 880 * TimeSpan.TicksPerMillisecond - 1, 880 * TimeSpan.TicksPerMillisecond, 880 * TimeSpan.TicksPerMillisecond + 1 })
            Assert(LyricTimeline.FindActiveIndex(leadBoundary, TimeSpan.FromTicks(ticks), 0) == BaselineTimeline.Find(leadBoundary, TimeSpan.FromTicks(ticks)), "120ms boundary to one tick");
        var extreme = new List<LyricLine> { new() { Time = TimeSpan.MinValue }, new() { Time = TimeSpan.MaxValue } };
        Assert(LyricTimeline.FindActiveIndex(extreme, TimeSpan.FromTicks(long.MaxValue - 120 * TimeSpan.TicksPerMillisecond)) == 1, "largest safe addition includes last line");
        Assert(LyricTimeline.FindActiveIndex(extreme, TimeSpan.MaxValue) == 1, "max timestamp retained");
        bool oldOverflow = false;
        try { BaselineTimeline.Find(extreme, TimeSpan.MaxValue); } catch (OverflowException) { oldOverflow = true; }
        Assert(oldOverflow, "document baseline positive overflow");
        Assert(LyricTimeline.FindActiveIndex(extreme, TimeSpan.MinValue) == 0, "min position no wraparound");
        Assert(LyricTimeline.FindActiveIndex(new List<LyricLine> { new() { Time = TimeSpan.Zero }, new() { Time = TimeSpan.Zero } }, TimeSpan.Zero, 0) == 1,
            "duplicate active time chooses last");

        // Execute both complete real methods, extracted from source; compare model display state
        // after sequential updates, jumps, rewinds, repeated ticks and list replacement.
        var before = new BaselineHarness(Lines(300, 1000));
        var after = new CurrentHarness(Lines(300, 1000));
        foreach (int ms in new[] { -121, -120, 0, 0, 1000, 1001, 250000, 500, 299000, -500, 10000 })
        {
            before.Tick(TimeSpan.FromMilliseconds(ms));
            after.Tick(TimeSpan.FromMilliseconds(ms));
            Assert(before.Active == after.Active && before.DesktopIndex == after.DesktopIndex, "both consumers active state");
            for (int i = 0; i < before.Lines.Count; i++)
            {
                var a = before.Lines[i]; var b = after.Lines[i];
                Assert(a.IsActive == b.IsActive && a.BlurRadius == b.BlurRadius && a.LineOpacity == b.LineOpacity,
                    "display state unchanged after seek " + ms);
            }
        }
        before.SetLines([]); after.SetLines([]);
        before.Tick(TimeSpan.Zero); after.Tick(TimeSpan.Zero);
        Assert(before.Active == after.Active && before.DesktopIndex == after.DesktopIndex, "empty consumer behavior");
        before.SetLines(Lines(3, 1)); after.SetLines(Lines(3, 1));
        before.Tick(TimeSpan.Zero); after.Tick(TimeSpan.Zero);
        Assert(before.Active == after.Active && before.DesktopIndex == after.DesktopIndex, "stale hint after replacement");
        CheckDisplaySequences(random);
        Console.WriteLine($"PASS {_assertions:N0} assertions (baseline 11b0caa; seed 41377)");
    }

    private static void SameDisplay(BaselineHarness baseline, CurrentHarness current)
    {
        Assert(baseline.Active == current.Active && baseline.DesktopIndex == current.DesktopIndex, "active indexes");
        Assert(baseline.ScrollCalls == current.ScrollCalls, "main scroll requests");
        var aDesktop = baseline.DesktopView; var bDesktop = current.DesktopView;
        Assert(aDesktop.Active == bDesktop.Active && aDesktop.MainText == bDesktop.MainText && aDesktop.TranslationText == bDesktop.TranslationText &&
            aDesktop.Animate == bDesktop.Animate && aDesktop.ScrollCalls == bDesktop.ScrollCalls, "desktop text, translation, animation and scrolling");
        for (int i = 0; i < baseline.Lines.Count; i++)
        {
            var a = baseline.Lines[i]; var b = current.Lines[i];
            Assert(a.IsActive == b.IsActive && a.BlurRadius == b.BlurRadius && a.LineOpacity == b.LineOpacity, "all main row visible states");
            var da = aDesktop.Items[i]; var db = bDesktop.Items[i];
            Assert(da.LineOpacity == db.LineOpacity && da.Text == db.Text && da.Translation == db.Translation && da.MainFontSize == db.MainFontSize &&
                da.ShowTranslation == db.ShowTranslation, "all desktop row display states");
        }
    }

    private static void CheckDisplaySequences(Random random)
    {
        foreach (int count in new[] { 1, 2, 300, 10000 })
        {
            var baseline = new BaselineHarness(Lines(count, 10));
            var current = new CurrentHarness(Lines(count, 10));
            Assert(current.Lines.All(x => x.LineOpacity == 0.45 && x.BlurRadius == 0 && !x.IsActive), "untouched main defaults");
            Assert(current.DesktopView.Items.All(x => x.LineOpacity == 0.24 && x.MainFontSize == 22), "untouched desktop defaults");
            SameDisplay(baseline, current);
            for (int step = 0; step < 800; step++)
            {
                if (step % 97 == 0) { baseline.ResetActive(); current.ResetActive(); }
                if (step % 131 == 0) { baseline.DesktopView.ResetActive(); current.DesktopView.ResetActive(); }
                if (step % 43 == 0) { bool blur = (step / 43 % 2) == 0; baseline.SetBlur(blur); current.SetBlur(blur); }
                bool immersive = step % 3 != 0, translation = step % 5 != 0, scroll = step % 7 != 0;
                baseline.DesktopView.SetModes(immersive, translation, scroll);
                current.DesktopView.SetModes(immersive, translation, scroll);
                baseline.SetScroll(scroll); current.SetScroll(scroll);
                if (step == 400)
                {
                    // Deliberately retain the caller's old index to exercise stale cache fallback.
                    baseline.SetLines(Lines(count, 10)); current.SetLines(Lines(count, 10));
                }
                var pos = TimeSpan.FromMilliseconds(step % 4 == 0 ? -200 : random.Next(-200, count * 10 + 1000));
                baseline.Tick(pos); current.Tick(pos); SameDisplay(baseline, current);
                baseline.Tick(pos); current.Tick(pos); SameDisplay(baseline, current);
            }
        }
        // Dense duplicate lines, empty rows and translations exercise classic fallback text.
        var a = new BaselineHarness(new List<LyricLine> { new() { Text = "  main  ", Translation = "  trans  " }, new() { Time = TimeSpan.FromSeconds(1), Text = " " } });
        var b = new CurrentHarness(new List<LyricLine> { new() { Text = "  main  ", Translation = "  trans  " }, new() { Time = TimeSpan.FromSeconds(1), Text = " " } });
        foreach (bool immersive in new[] { false, true })
        foreach (bool translation in new[] { false, true })
        {
            a.DesktopView.SetModes(immersive, translation, true); b.DesktopView.SetModes(immersive, translation, true);
            foreach (int ms in new[] { -200, 0, 1000, 0, -200 })
            {
                a.Tick(TimeSpan.FromMilliseconds(ms)); b.Tick(TimeSpan.FromMilliseconds(ms)); SameDisplay(a, b);
            }
        }
    }

    private static (double Ms, long Bytes) Sample(Action action)
    {
        long allocation = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        action();
        return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - allocation);
    }

    private static void Bench(string name, int operations, Action baseline, Action optimized)
    {
        // Alternating order limits systematic warmup and temperature bias.
        for (int i = 0; i < 3; i++) { baseline(); optimized(); }
        var old = new (double Ms, long Bytes)[Rounds];
        var cur = new (double Ms, long Bytes)[Rounds];
        for (int i = 0; i < Rounds; i++)
        {
            if ((i & 1) == 0) { old[i] = Sample(baseline); cur[i] = Sample(optimized); }
            else { cur[i] = Sample(optimized); old[i] = Sample(baseline); }
        }
        double oldMs = old.Select(x => x.Ms).Order().ElementAt(Rounds / 2);
        double curMs = cur.Select(x => x.Ms).Order().ElementAt(Rounds / 2);
        Console.WriteLine($"RESULT {name}: ops={operations}; baseline_ms={oldMs:F4}; optimized_ms={curMs:F4}; speedup={oldMs / curMs:F2}x; baseline_B/op={old.Select(x => x.Bytes).Order().ElementAt(Rounds / 2) / (double)operations:F1}; optimized_B/op={cur.Select(x => x.Bytes).Order().ElementAt(Rounds / 2) / (double)operations:F1}");
        Console.WriteLine("  baseline_samples_ms=" + string.Join(",", old.Select(x => x.Ms.ToString("F4", CultureInfo.InvariantCulture))));
        Console.WriteLine("  optimized_samples_ms=" + string.Join(",", cur.Select(x => x.Ms.ToString("F4", CultureInfo.InvariantCulture))));
    }

    private static void TimelineBench(string name, int count, TimeSpan[] positions, int lookupPasses, int fullPasses, int spacingMs = -1)
    {
        if (spacingMs < 0) spacingMs = count == 300 ? 1000 : 10;
        var lines = Lines(count, spacingMs);
        Bench(name + "/lookup", positions.Length * lookupPasses,
            () => { long sum = 0; for (int p = 0; p < lookupPasses; p++) foreach (var pos in positions) sum += BaselineTimeline.Find(lines, pos); _sink = sum; },
            () => { long sum = 0; int hint = -1; for (int p = 0; p < lookupPasses; p++) foreach (var pos in positions) { hint = LyricTimeline.FindActiveIndex(lines, pos, hint); sum += hint; } _sink = sum; });
        var baseline = new BaselineHarness(Lines(count, spacingMs));
        var optimized = new CurrentHarness(Lines(count, spacingMs));
        Bench(name + "/lyric-update-cpu",  positions.Length * fullPasses,
            () => { for (int p = 0; p < fullPasses; p++) foreach (var pos in positions) baseline.Tick(pos); _sink = baseline.Active; },
            () => { for (int p = 0; p < fullPasses; p++) foreach (var pos in positions) optimized.Tick(pos); _sink = optimized.Active; });
    }

    public static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine($"Environment: {RuntimeInformation.FrameworkDescription}; {RuntimeInformation.OSDescription}; {RuntimeInformation.ProcessArchitecture}; logical CPUs={Environment.ProcessorCount}; workstationGC={!System.Runtime.GCSettings.IsServerGC}; StopwatchFrequency={Stopwatch.Frequency}");
#if DEBUG
        throw new InvalidOperationException("Use Release configuration for comparable measurements.");
#endif
        Console.WriteLine("Configuration=Release; TFM=net10.0-windows; DOTNET_ROLL_FORWARD=" + Environment.GetEnvironmentVariable("DOTNET_ROLL_FORWARD") + "; DOTNET_TieredCompilation=" + Environment.GetEnvironmentVariable("DOTNET_TieredCompilation"));
        if (args.Contains("--cold-only"))
        {
            Bench("cold-10000-build-models-plus-first-seek", 20,
                () => { for (int i = 0; i < 20; i++) { var harness = new BaselineHarness(Lines(10000, 10)); harness.Tick(TimeSpan.FromSeconds(90)); _sink = harness.Active; } },
                () => { for (int i = 0; i < 20; i++) { var harness = new CurrentHarness(Lines(10000, 10)); harness.Tick(TimeSpan.FromSeconds(90)); _sink = harness.Active; } });
            return;
        }
        Correctness();
        if (args.Contains("--checks-only")) return;
        var sequential = Enumerable.Range(0, 6000).Select(i => TimeSpan.FromMilliseconds(i * 50)).ToArray();
        TimelineBench("normal-300-sequential", 300, sequential, 100, 10);
        var random = new Random(41377);
        var normalSeeks = Enumerable.Range(0, 4000).Select(i => TimeSpan.FromMilliseconds(i % 4 == 0 ? 0 : random.Next(0, 300000))).ToArray();
        TimelineBench("normal-300-seeks", 300, normalSeeks, 100, 10);
        var longSequential = Enumerable.Range(0, 20000).Select(i => TimeSpan.FromMilliseconds(i * 50)).ToArray();
        TimelineBench("long-10000-sequential", 10000, longSequential, 1, 1, 100);
        var seeks = Enumerable.Range(0, 4000).Select(i => TimeSpan.FromMilliseconds(i % 4 == 0 ? 0 : random.Next(0, 100000))).ToArray();
        TimelineBench("stress-10000-seeks", 10000, seeks, 2, 1);
        var main = string.Concat(Enumerable.Range(0, 300).Select(i => Stamp(i * 1000) + "normal " + i + "\n"));
        var trans = string.Concat(Enumerable.Range(0, 300).Select(i => Stamp(i * 1000 + 50) + "translated " + i + "\n"));
        var dense = string.Concat(Enumerable.Range(0, 4000).Select(i => "[00:01.000]duplicate-" + i + "\n"));
        EqualLyrics(BaselineLrcParser.Parse(main, trans), LrcParser.Parse(main, trans), "normal benchmark input");
        EqualLyrics(BaselineLrcParser.Parse(dense, dense), LrcParser.Parse(dense, dense), "stress benchmark input");
        Bench("normal-300/parse", 100,
            () => { for (int i = 0; i < 100; i++) _sink = BaselineLrcParser.Parse(main, trans).Count; },
            () => { for (int i = 0; i < 100; i++) _sink = LrcParser.Parse(main, trans).Count; });
        Bench("stress-4000-duplicates/parse", 1,
            () => _sink = BaselineLrcParser.Parse(dense, dense).Count,
            () => _sink = LrcParser.Parse(dense, dense).Count);
        // A finite pure-CPU lyric session: parse once, then main+desktop update at 20 Hz.
        // WPF binding/rendering, audio, HTTP and account state are not represented here.
        Bench("normal-session-parse-plus-6000-ticks", 1,
            () => { var harness = new BaselineHarness(BaselineLrcParser.Parse(main, trans)); foreach (var pos in sequential) harness.Tick(pos); _sink = harness.Active; },
            () => { var harness = new CurrentHarness(LrcParser.Parse(main, trans)); foreach (var pos in sequential) harness.Tick(pos); _sink = harness.Active; });
        Console.WriteLine($"DONE sink={_sink}; assertions={_assertions}; samples={Rounds}; warmup=3; order=alternating");
    }
}
