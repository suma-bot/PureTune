using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;

// No main-project build/reference and no default account/config paths are used.
if (args is ["--writer", var file, var prefix])
{
    var writer = new MixedPlaylistStore(file);
    for (var i = 0; i < 12; i++) writer.Create(prefix + i);
    return;
}

var root = Path.Combine(Path.GetTempPath(), "PureTune-LibraryChecks-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var checks = 0;
try
{
    void Check(bool success, string description)
    {
        if (!success) throw new Exception("FAIL: " + description);
        checks++;
        Console.WriteLine("PASS: " + description);
    }
    void Throws<T>(Action action, string description) where T : Exception
    {
        try { action(); }
        catch (T) { Check(true, description); return; }
        throw new Exception("FAIL (no " + typeof(T).Name + "): " + description);
    }
    TrackItem Song(long id = 1, MusicSource source = MusicSource.Netease, string mid = "") => new()
    {
        Id = id, Source = source, ExternalId = mid, Name = "歌 " + id,
        Artists = "歌手", PrimaryArtistId = 10, PrimaryArtistName = "歌手",
        ArtistList = [new() { Id = 10, Name = "歌手", ExternalId = "singer-mid" }],
        MediaMid = "media-mid", ExternalArtistId = "artist-mid", ExternalAlbumId = "album-mid",
        Album = "专辑", AlbumId = 30, DurationMs = 120_000,
        IsPlaying = true, IsLiked = true, Index = 88, Fee = 1,
        CoverUrl = "https://example.invalid/temporary?token=never-save"
    };

    var path = Path.Combine(root, "正常 中文", "mixed.json");
    var store = new MixedPlaylistStore(path);
    Check(store.List().Count == 0 && !File.Exists(path) && !Directory.Exists(Path.GetDirectoryName(path)), "missing read is empty without creating directories/files");
    var id = store.Create("  混合清单  ");
    Check(store.Read().Single().Name == "混合清单" && store.List().Single().Tracks.Count == 0, "create trims name and allows empty playlist");
    Throws<ArgumentException>(() => store.Create(" "), "reject empty name");
    Throws<ArgumentException>(() => store.Create(new string('x', 81)), "reject overlong name");
    Throws<ArgumentException>(() => store.Create("bad\nname"), "reject control characters in name");
    store.Create(new string('x', 80));
    Check(store.Read().Count == 2, "80 character name accepted");
    Throws<ArgumentException>(() => store.Create(" 混合清单 "), "reject duplicate trimmed name");
    var caseId = store.Create("Case");
    Throws<ArgumentException>(() => store.Create("case"), "reject duplicate name ignoring case");
    Throws<ArgumentException>(() => store.Rename(caseId, "混合清单"), "rename also rejects duplicate");
    store.Rename(caseId, "Changed");
    Check(store.Read().Any(p => p.Id == caseId && p.Name == "Changed"), "rename persists");
    var netease = Song(7);
    var qq = Song(7, MusicSource.QQ, " qq-mid ");
    Check(store.AddTrack(id, netease) && store.AddTrack(id, qq), "same numeric ID in different sources is distinct");
    Check(!store.AddTrack(id, Song(999, MusicSource.QQ, "qq-mid")) && !store.AddTrack(id, Song(7)), "source stable identity prevents duplicate songs");
    Check(store.AddTrack(id, Song(7, MusicSource.QQ, "QQ-mid")), "QQ mid equality is ordinal and case sensitive");
    var restored = new MixedPlaylistStore(path).Read().Single(p => p.Id == id).Tracks;
    var savedQq = restored.Single(t => t.ExternalId == "qq-mid");
    Check(savedQq.MediaMid == "media-mid" && savedQq.ExternalArtistId == "artist-mid" &&
        savedQq.ExternalAlbumId == "album-mid" && savedQq.ArtistList[0].ExternalId == "singer-mid" &&
        savedQq.PrimaryArtistId == 10 && savedQq.AlbumId == 30, "QQ playback and artist/album metadata roundtrip");
    Check(!savedQq.IsPlaying && !savedQq.IsLiked && savedQq.Index == 0 && savedQq.CoverUrl == "", "temporary play, account state and URLs excluded");
    Check(savedQq.Fee == qq.Fee && savedQq.VipBadge == "VIP", "fee metadata and original VIP badge survive roundtrip");
    var json = File.ReadAllText(path);
    Check(!json.Contains("token=") && !json.Contains("IsPlaying") && !json.Contains("IsLiked") && !json.Contains("example.invalid"), "serialized allowlist excludes transient fields");
    var coverId = store.Create("公开封面");
    var covers = new (string Input, string Expected)[]
    {
        ("https://p1.music.126.net/hash_abc==/109951234.jpg?param=300y300&token=never-save#x", "https://p1.music.126.net/hash_abc==/109951234.jpg"),
        ("https://p4.music.126.net/hash/123.png", "https://p4.music.126.net/hash/123.png"),
        ("https://p1.music.126.net.evil.invalid/hash/123.jpg", ""),
        ("https://guest@p1.music.126.net/hash/123.jpg", ""),
        ("https://p1.music.126.net:443/hash/123.jpg", ""),
        ("https://p1.music.126.net:444/hash/123.jpg", ""),
        ("http://p1.music.126.net/hash/123.jpg", ""),
        ("file:///tmp/123.jpg", ""),
        ("https://p1.music.126.net/hash/123.mp3", ""),
        ("https://p1.music.126.net/hash/123.jpg/evil", ""),
        ("https://p1.music.126.net/hash/%31%32%33.jpg", ""),
        ("https://y.gtimg.cn/music/photo_new/T002R300x300M000Album123.jpg?token=never-save", "")
    };
    for (var i = 0; i < covers.Length; i++)
    {
        var songWithCover = Song(10_000 + i); songWithCover.CoverUrl = covers[i].Input;
        store.AddTrack(coverId, songWithCover);
        Check(store.Read().Single(p => p.Id == coverId).Tracks.Last().CoverUrl == covers[i].Expected,
            "Netease static image allowlist case " + i);
    }
    var qqCover = Song(1, MusicSource.QQ, "cover-song");
    qqCover.ExternalAlbumId = "Album123";
    qqCover.CoverUrl = "https://untrusted.invalid/private?token=never-save";
    store.AddTrack(coverId, qqCover);
    Check(store.Read().Single(p => p.Id == coverId).Tracks.Last().CoverUrl ==
        "https://y.gtimg.cn/music/photo_new/T002R300x300M000Album123.jpg", "QQ cover rebuilt from public album mid");
    var qqStatic = Song(2, MusicSource.QQ, "static-song");
    qqStatic.CoverUrl = "https://y.gtimg.cn/music/photo_new/T002R500x500M000Abc123.jpg?max_age=2592000&token=never-save";
    store.AddTrack(coverId, qqStatic);
    Check(store.Read().Single(p => p.Id == coverId).Tracks.Last().CoverUrl ==
        "https://y.gtimg.cn/music/photo_new/T002R500x500M000Abc123.jpg", "QQ static cover strips all query parameters");
    Check(!File.ReadAllText(path).Contains("never-save"), "cover query tokens never persisted");
    savedQq.Name = "local mutation";
    Check(store.Read().Single(p => p.Id == id).Tracks.All(t => t.Name != "local mutation"), "read results are detached from persisted state");
    Throws<ArgumentNullException>(() => store.AddTrack(id, null!), "null track rejected");
    Throws<ArgumentException>(() => store.AddTrack(id, Song(0)), "invalid Netease ID rejected");
    Throws<ArgumentException>(() => store.AddTrack(id, Song(-2)), "negative Netease ID rejected");
    Throws<ArgumentException>(() => store.AddTrack(id, Song(5, MusicSource.QQ)), "QQ numeric ID without songmid rejected");
    Throws<ArgumentException>(() => store.AddTrack(id, Song(1, (MusicSource)99)), "unknown source rejected");
    var blank = Song(); blank.Name = " ";
    Throws<ArgumentException>(() => store.AddTrack(id, blank), "blank song name rejected");
    var badDuration = Song(); badDuration.DurationMs = -1;
    Throws<ArgumentException>(() => store.AddTrack(id, badDuration), "negative duration rejected");
    var tooLong = Song(); tooLong.DurationMs = long.MaxValue / TimeSpan.TicksPerMillisecond + 1;
    Throws<ArgumentException>(() => store.AddTrack(id, tooLong), "duration beyond TimeSpan maximum rejected");
    var zeroDuration = Song(20_001); zeroDuration.DurationMs = 0;
    Check(store.AddTrack(id, zeroDuration) && store.Read().Single(p => p.Id == id).Tracks.Last().DurationText == "00:00", "zero duration accepted and formats safely");
    var maxDuration = Song(20_002); maxDuration.DurationMs = long.MaxValue / TimeSpan.TicksPerMillisecond;
    Check(store.AddTrack(id, maxDuration) && store.Read().Single(p => p.Id == id).Tracks.Last().DurationText.Length > 0, "maximum representable whole milliseconds formats safely");
    var qqWithOwner = Song(20_003, MusicSource.QQ, "qq-cloud-invalid"); qqWithOwner.CloudOwnerId = 12;
    Throws<ArgumentException>(() => store.AddTrack(id, qqWithOwner), "QQ song cannot carry Netease cloud owner");
    var brokenArtist = Song(); brokenArtist.ArtistList = [null!];
    Throws<ArgumentException>(() => store.AddTrack(id, brokenArtist), "null artist metadata rejected");
    var beforeInvalid = File.ReadAllBytes(path);
    Throws<ArgumentException>(() => store.Create("atomic invalid", blank), "invalid first track prevents playlist creation");
    Check(beforeInvalid.SequenceEqual(File.ReadAllBytes(path)), "failed create leaves original bytes unchanged");
    var firstId = store.Create("first track", Song(23));
    Check(store.Read().Single(p => p.Id == firstId).Tracks.Single().Id == 23, "create with first song commits together");
    var cloud = Song(123); cloud.CloudOwnerId = 456;
    var cloudId = store.Create("云盘", cloud);
    Check(store.Read().Single(p => p.Id == cloudId).Tracks.Single().CloudOwnerId == 456, "cloud upload song ID and owner survive roundtrip");
    var otherOwner = Song(123); otherOwner.CloudOwnerId = 789;
    Check(store.AddTrack(cloudId, otherOwner) && store.AddTrack(cloudId, Song(123)), "cloud owners and public same-ID song remain distinct");
    Check(store.RemoveTrack(id, Song(5, MusicSource.QQ, "qq-mid")) && !store.RemoveTrack(id, qq), "remove uses source/mid identity and reports missing song");
    Check(store.Read().Single(p => p.Id == id).Tracks.Any(t => t.Source == MusicSource.Netease && t.Id == 7), "removing QQ leaves equal-number Netease track");
    store.Delete(firstId);
    Throws<KeyNotFoundException>(() => store.Delete(firstId), "missing playlist deletion reports stale UI");
    Throws<KeyNotFoundException>(() => store.AddTrack(Guid.NewGuid(), Song()), "missing add destination reports stale UI");

    void ProtectedMalformed(string content, string label)
    {
        var malformed = Path.Combine(root, "bad-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(malformed, content);
        var original = File.ReadAllBytes(malformed);
        var damaged = new MixedPlaylistStore(malformed);
        Throws<InvalidDataException>(() => damaged.Read(), label + " read reports error");
        Throws<InvalidDataException>(() => damaged.Create("replacement"), label + " write reports error");
        Check(original.SequenceEqual(File.ReadAllBytes(malformed)), label + " bytes preserved");
    }
    ProtectedMalformed("", "empty file");
    ProtectedMalformed("{broken", "corrupt JSON");
    ProtectedMalformed("null", "null document");
    ProtectedMalformed("{}", "missing version");
    ProtectedMalformed("{\"Version\":2,\"Playlists\":[]}", "future version");
    ProtectedMalformed("{\"Version\":\"1\",\"Playlists\":[]}", "wrong version type");
    ProtectedMalformed("{\"Version\":1}", "missing playlist list");
    ProtectedMalformed("{\"Version\":1,\"Version\":1,\"Playlists\":[]}", "duplicate JSON fields");
    ProtectedMalformed("{\"Version\":1,\"Playlists\":null}", "null playlist list");
    ProtectedMalformed("{\"Version\":1,\"Playlists\":[],\"FutureData\":true}", "unknown schema member");
    var duplicate = JsonNode.Parse(File.ReadAllText(path))!;
    var playlists = duplicate["Playlists"]!.AsArray();
    playlists.Add(playlists[0]!.DeepClone());
    ProtectedMalformed(duplicate.ToJsonString(), "duplicate playlist ID/name");
    var badTrack = JsonNode.Parse(File.ReadAllText(path))!;
    badTrack["Playlists"]![0]!["Tracks"]![0]!["Id"] = 0;
    ProtectedMalformed(badTrack.ToJsonString(), "invalid stored song");

    foreach (var invalidDuration in new[] { -1L, long.MaxValue / TimeSpan.TicksPerMillisecond + 1, long.MaxValue })
    {
        var invalidStoredDuration = JsonNode.Parse(File.ReadAllText(path))!;
        invalidStoredDuration["Playlists"]![0]!["Tracks"]![0]!["DurationMs"] = invalidDuration;
        ProtectedMalformed(invalidStoredDuration.ToJsonString(), "stored invalid duration " + invalidDuration);
    }
    var invalidStoredOwner = JsonNode.Parse(File.ReadAllText(path))!;
    var storedQq = invalidStoredOwner["Playlists"]![0]!["Tracks"]!.AsArray().First(t => t!["Source"]!.GetValue<int>() == (int)MusicSource.QQ)!;
    storedQq["CloudOwnerId"] = 9;
    ProtectedMalformed(invalidStoredOwner.ToJsonString(), "stored QQ cloud owner");
    foreach (var storedPlaylist in store.Read())
    {
        var keys = storedPlaylist.Tracks.Select(TrackKey.From).ToArray();
        Check(keys.Distinct().Count() == keys.Length, "stored identity agrees with playback TrackKey: " + storedPlaylist.Name);
    }

    var protectedPath = Path.Combine(root, "save-failure.json");
    var failingStore = new MixedPlaylistStore(protectedPath);
    failingStore.Create("original");
    var originalBytes = File.ReadAllBytes(protectedPath);
    using (var blocker = new FileStream(protectedPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        Throws<IOException>(() => failingStore.Create("must fail"), "replace failure propagates to UI");
    Check(originalBytes.SequenceEqual(File.ReadAllBytes(protectedPath)), "failed atomic replace preserves previous document");
    Check(!Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories).Any(), "failed writes clean temporary files");
    var failedCreatePath = Path.Combine(root, "destination-is-directory");
    Directory.CreateDirectory(failedCreatePath);
    Throws<UnauthorizedAccessException>(() => new MixedPlaylistStore(failedCreatePath).Create("x"), "inaccessible destination is not treated as empty data");

    // Independent instances reread instead of saving stale cached copies.
    var parallelPath = Path.Combine(root, "parallel.json");
    Parallel.For(0, 30, i => new MixedPlaylistStore(parallelPath).Create("thread-" + i));
    Check(new MixedPlaylistStore(parallelPath).Read().Count == 30, "concurrent independent instances retain all changes");
    var sameId = new MixedPlaylistStore(parallelPath).Create("shared");
    Parallel.For(0, 40, i => new MixedPlaylistStore(parallelPath).AddTrack(sameId, Song(i + 1)));
    Check(new MixedPlaylistStore(parallelPath).Read().Single(p => p.Id == sameId).Tracks.Count == 40, "concurrent additions to one playlist retain all songs");
    var executable = Environment.ProcessPath!;
    Process Spawn(string prefix)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false };
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(typeof(Program).Assembly.Location);
        info.ArgumentList.Add("--writer"); info.ArgumentList.Add(parallelPath); info.ArgumentList.Add(prefix);
        return Process.Start(info)!;
    }
    using var processA = Spawn("process-A-");
    using var processB = Spawn("process-B-");
    processA.WaitForExit(); processB.WaitForExit();
    Check(processA.ExitCode == 0 && processB.ExitCode == 0, "independent process writers complete");
    Check(new MixedPlaylistStore(parallelPath).Read().Count == 55, "cross-process writes retain every playlist");

    // Batch operations & summaries
    var batchPath = Path.Combine(root, "batch.json");
    var batchStore = new MixedPlaylistStore(batchPath);
    var batchId = batchStore.Create("批量歌单", [Song(1), Song(2), Song(1), Song(3)]);
    var afterCreate = batchStore.Read().Single(p => p.Id == batchId);
    Check(afterCreate.Tracks.Select(t => t.Id).SequenceEqual([1, 2, 3]), "batch Create deduplicates preserving input order");
    var (added1, skipped1) = batchStore.AddTracks(batchId, [Song(2), Song(4), Song(5), Song(4)]);
    Check(added1 == 2 && skipped1 == 2, "AddTracks reports exact added and skipped counts");
    Check(batchStore.Read().Single(p => p.Id == batchId).Tracks.Select(t => t.Id).SequenceEqual([1, 2, 3, 4, 5]), "AddTracks preserves order");
    var mtimeBeforeNoop = File.GetLastWriteTimeUtc(batchPath);
    Thread.Sleep(25);
    var (addedNoop, skippedNoop) = batchStore.AddTracks(batchId, [Song(1), Song(3)]);
    Check(addedNoop == 0 && skippedNoop == 2 && File.GetLastWriteTimeUtc(batchPath) == mtimeBeforeNoop, "AddTracks performs zero disk writes on duplicate no-op");
    var removedCount = batchStore.RemoveTracks(batchId, [Song(2), Song(4), Song(999)]);
    Check(removedCount == 2 && batchStore.Read().Single(p => p.Id == batchId).Tracks.Select(t => t.Id).SequenceEqual([1, 3, 5]), "RemoveTracks removes matching keys atomically");
    var summaries = batchStore.ListSummaries();
    Check(summaries.Count == 1 && summaries[0].Id == batchId && summaries[0].Name == "批量歌单" && summaries[0].TrackCount == 3, "ListSummaries matches persisted metadata");

    // Benchmark: 100 tracks via 1 batch AddTracks vs 100 sequential AddTrack calls
    var benchTracks = Enumerable.Range(1000, 100).Select(i => Song(i)).ToList();
    var singleBenchStore = new MixedPlaylistStore(Path.Combine(root, "bench-single.json"));
    var singleBenchId = singleBenchStore.Create("single-bench");
    var swSingle = System.Diagnostics.Stopwatch.StartNew();
    foreach (var t in benchTracks) singleBenchStore.AddTrack(singleBenchId, t);
    swSingle.Stop();
    var batchBenchStore = new MixedPlaylistStore(Path.Combine(root, "bench-batch.json"));
    var batchBenchId = batchBenchStore.Create("batch-bench");
    var swBatch = System.Diagnostics.Stopwatch.StartNew();
    batchBenchStore.AddTracks(batchBenchId, benchTracks);
    swBatch.Stop();
    double batchRatio = swSingle.Elapsed.TotalMilliseconds / Math.Max(0.01, swBatch.Elapsed.TotalMilliseconds);
    Console.WriteLine($"BENCH mixed-store 100-track import | sequentialAddTrack={swSingle.Elapsed.TotalMilliseconds:F2}ms batchAddTracks={swBatch.Elapsed.TotalMilliseconds:F2}ms ratio={batchRatio:F1}x");

    Console.WriteLine($"LibraryChecks passed: {checks} checks; all data isolated in a temporary directory.");
}
finally
{
    // Only this test's exact, newly created directory is removed.
    if (Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(root).StartsWith("PureTune-LibraryChecks-", StringComparison.Ordinal))
        Directory.Delete(root, recursive: true);
}
