using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public partial class NeteaseApiClient : IDisposable
{
    private const string BaseUrl = "https://music.163.com";
    private const string EapiBaseUrl = "https://interface3.music.163.com";
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    private readonly CookieContainer _cookies = new();
    private readonly HttpClient _http;
    private readonly string _sessionFilePath;
    private readonly Dictionary<string, (string Url, string? Level, long Size, DateTime ExpiresAt)> _urlCache = new();
    private readonly object _urlCacheLock = new();
    private long _sessionRevision;

    public UserProfile CurrentUser { get; private set; } = new();

    public NeteaseApiClient() : this(null, null) { }

    // A supplied handler and session path keep offline checks away from real accounts.
    internal NeteaseApiClient(HttpMessageHandler? handler, string? sessionFilePath)
    {
        _sessionFilePath = sessionFilePath ?? Path.Combine(AppPaths.DataDirectory, "session.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_sessionFilePath)!);
        handler ??= new HttpClientHandler
        {
            CookieContainer = _cookies,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            AllowAutoRedirect = false
        };

        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.163.com/");
        _http.DefaultRequestHeaders.TryAddWithoutValidation("Origin", "https://music.163.com");

        // Standard baseline cookies
        AddCookie("os", "pc");
        AddCookie("appver", "3.0.18.203152");
        AddCookie("channel", "netease");

        LoadSession();
    }

    private void AddCookie(string name, string value)
    {
        var uri1 = new Uri(BaseUrl);
        var uri2 = new Uri(EapiBaseUrl);
        _cookies.Add(uri1, new Cookie(name, value, "/", ".music.163.com"));
        _cookies.Add(uri2, new Cookie(name, value, "/", ".music.163.com"));
    }

    private string GetCsrfToken()
    {
        var col = _cookies.GetCookies(new Uri(BaseUrl));
        return col["__csrf"]?.Value ?? string.Empty;
    }

    private void LoadSession()
    {
        try
        {
            if (!File.Exists(_sessionFilePath))
                return;

            var json = File.ReadAllText(_sessionFilePath);
            var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (dict == null)
                return;

            foreach (var kv in dict)
            {
                if (!string.IsNullOrEmpty(kv.Value))
                    AddCookie(kv.Key, kv.Value);
            }
        }
        catch
        {
            // Ignore corrupt session file
        }
    }

    public void SaveSession()
    {
        try
        {
            var col = _cookies.GetCookies(new Uri(BaseUrl));
            var dict = new Dictionary<string, string>();
            foreach (Cookie c in col)
            {
                dict[c.Name] = c.Value;
            }
            File.WriteAllText(_sessionFilePath, JsonSerializer.Serialize(dict));
        }
        catch
        {
            // Ignore write errors
        }
    }

    /// <summary>Invalidates signed URLs and in-flight URL requests when account/session state changes.</summary>
    public void ClearPlaybackUrlCache()
    {
        lock (_urlCacheLock)
        {
            _sessionRevision++;
            _urlCache.Clear();
        }
    }

    public void Logout()
    {
        lock (_urlCacheLock)
        {
            ClearPlaybackUrlCache();
            CurrentUser = new UserProfile();
            AddCookie("MUSIC_U", "");
            AddCookie("__csrf", "");
        }
        try
        {
            if (File.Exists(_sessionFilePath))
                File.Delete(_sessionFilePath);
        }
        catch { }
    }

    private async Task<JsonDocument> PostWeApiAsync(string path, object payload, CancellationToken ct = default,
        bool useInterfaceHost = false)
    {
        var csrf = GetCsrfToken();
        var json = JsonSerializer.Serialize(payload);
        var encrypted = NeteaseCrypto.EncryptWeApi(json);

        var url = $"{(useInterfaceHost ? "https://interface.music.163.com" : BaseUrl)}{path}";
        if (!string.IsNullOrEmpty(csrf))
        {
            url += (url.Contains('?') ? "&" : "?") + $"csrf_token={Uri.EscapeDataString(csrf)}";
        }

        using var content = new FormUrlEncodedContent(encrypted);
        using var resp = await _http.PostAsync(url, content, ct);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct);
        return JsonDocument.Parse(text);
    }

    private async Task<JsonDocument> PostEApiAsync(string apiPath, object payload, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(payload);
        var encrypted = NeteaseCrypto.EncryptEApi(apiPath, json);

        var eapiUrl = $"{EapiBaseUrl}{apiPath.Replace("/api/", "/eapi/")}";
        using var content = new FormUrlEncodedContent(encrypted);
        using var resp = await _http.PostAsync(eapiUrl, content, ct);
        resp.EnsureSuccessStatusCode();
        var text = await resp.Content.ReadAsStringAsync(ct);
        return JsonDocument.Parse(text);
    }

    #region QR Login & User Account

    public async Task<string?> CreateQrKeyAsync(CancellationToken ct = default)
    {
        using var doc = await PostWeApiAsync("/weapi/login/qrcode/unikey", new { type = 1 }, ct);
        if (doc.RootElement.TryGetProperty("unikey", out var keyEl))
            return keyEl.GetString();
        return null;
    }

    public static string GetQrLoginUrl(string unikey) => $"https://music.163.com/login?codekey={unikey}";

    /// <summary>
    /// Returns (code, message): 800=expired, 801=waiting, 802=confirming, 803=success
    /// </summary>
    public async Task<(int Code, string Message)> CheckQrStatusAsync(string unikey, CancellationToken ct = default)
    {
        using var doc = await PostWeApiAsync("/weapi/login/qrcode/client/login", new { key = unikey, type = 1 }, ct);
        int code = doc.RootElement.TryGetProperty("code", out var c) ? c.GetInt32() : -1;
        string msg = doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
        if (code == 803)
        {
            ClearPlaybackUrlCache();
            SaveSession();
            await RefreshUserProfileAsync(ct);
        }
        return (code, msg);
    }

    public async Task<UserProfile> RefreshUserProfileAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        long revision;
        lock (_urlCacheLock) revision = _sessionRevision;
        UserProfile? nextUser = null;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/nuser/account/get", new { }, ct);
            if (doc.RootElement.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.Object)
            {
                nextUser = new UserProfile
                {
                    UserId = profile.TryGetProperty("userId", out var uid) ? uid.GetInt64() : 0,
                    Nickname = profile.TryGetProperty("nickname", out var nick) ? nick.GetString() ?? "" : "",
                    AvatarUrl = EnsureHttps(profile.TryGetProperty("avatarUrl", out var av) ? av.GetString() ?? "" : ""),
                    VipType = profile.TryGetProperty("vipType", out var vip) ? vip.GetInt32() : 0
                };
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        lock (_urlCacheLock)
        {
            if (revision != _sessionRevision)
                throw new OperationCanceledException("网易云账号已切换，请重新加载账号状态。", ct);
            nextUser ??= new UserProfile();
            if (nextUser.UserId != CurrentUser.UserId) ClearPlaybackUrlCache();
            CurrentUser = nextUser;
        }
        if (!nextUser.IsLoggedIn)
            await EnsureGuestCookieAsync(ct);
        return nextUser;
    }

    private async Task EnsureGuestCookieAsync(CancellationToken ct = default)
    {
        try
        {
            var col = _cookies.GetCookies(new Uri(BaseUrl));
            if (!string.IsNullOrEmpty(col["MUSIC_A"]?.Value) || !string.IsNullOrEmpty(col["MUSIC_U"]?.Value))
                return;

            // Standard NetEase anonymous visitor registration
            var deviceId = Guid.NewGuid().ToString("N").ToUpperInvariant();
            using var doc = await PostWeApiAsync("/weapi/register/anonimous", new
            {
                username = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{deviceId} 1"))
            }, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { }
    }

    #endregion

    #region Playlists, Daily Recommend & Search

    public async Task<List<PlaylistItem>> GetUserPlaylistsAsync(long userId, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        using var doc = await PostWeApiAsync("/weapi/user/playlist", new
        {
            uid = userId,
            limit = 100,
            offset = 0,
            includeVideo = true
        }, ct);

        if (doc.RootElement.TryGetProperty("playlist", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                long creatorId = 0;
                string creatorName = "";
                if (item.TryGetProperty("creator", out var creator) && creator.ValueKind == JsonValueKind.Object)
                {
                    creatorId = creator.TryGetProperty("userId", out var cid) ? cid.GetInt64() : 0;
                    creatorName = creator.TryGetProperty("nickname", out var cn) ? cn.GetString() ?? "" : "";
                }

                list.Add(new PlaylistItem
                {
                    Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                    Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                    TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                    CreatorName = creatorName,
                    Description = item.TryGetProperty("description", out var desc) ? desc.GetString() ?? "" : "",
                    IsMine = creatorId == userId
                });
            }
        }

        return list;
    }

    public async Task<List<PlaylistItem>> GetPersonalizedPlaylistsAsync(int limit = 14, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        using var doc = await PostWeApiAsync("/weapi/personalized/playlist", new { limit, total = true, n = 1000 }, ct);
        if (doc.RootElement.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                long playCount = 0;
                if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                    playCount = (long)pc.GetDouble();

                list.Add(new PlaylistItem
                {
                    Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                    Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                    CoverUrl = EnsureHttps(item.TryGetProperty("picUrl", out var cov) ? cov.GetString() ?? "" : ""),
                    TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                    PlayCount = playCount
                });
            }
        }
        return list;
    }

    /// <summary>分页拉取网易云热门精选歌单，支持按偏移量「换一批」刷新。</summary>
    public async Task<List<PlaylistItem>> GetTopPlaylistsAsync(int limit = 12, int offset = 0, string cat = "全部", CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/playlist/list", new
            {
                cat,
                order = "hot",
                limit,
                offset,
                total = true
            }, ct);
            if (doc.RootElement.TryGetProperty("playlists", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    long playCount = 0;
                    if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                        playCount = (long)pc.GetDouble();

                    list.Add(new PlaylistItem
                    {
                        Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                        Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                        TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                        PlayCount = playCount
                    });
                }
            }
        }
        catch { }
        return list;
    }

    public async Task<List<PlaylistItem>> GetTopListsAsync(int limit = 8, CancellationToken ct = default)
    {
        var list = new List<PlaylistItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/toplist", new { }, ct);
            if (doc.RootElement.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray().Take(limit))
                {
                    long playCount = 0;
                    if (item.TryGetProperty("playCount", out var pc) && pc.ValueKind == JsonValueKind.Number)
                        playCount = (long)pc.GetDouble();

                    list.Add(new PlaylistItem
                    {
                        Id = item.TryGetProperty("id", out var id) ? id.GetInt64() : 0,
                        Name = item.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(item.TryGetProperty("coverImgUrl", out var cov) ? cov.GetString() ?? "" : ""),
                        TrackCount = item.TryGetProperty("trackCount", out var tc) ? tc.GetInt32() : 0,
                        PlayCount = playCount,
                        UpdateFrequency = item.TryGetProperty("updateFrequency", out var uf) ? uf.GetString() ?? "" : ""
                    });
                }
            }
        }
        catch { }
        return list;
    }

    /// <summary>快速拉取歌单/排行榜第 1 首歌曲的高清专辑封面（仅取 n=1，极轻量）。</summary>
    public async Task<string?> GetPlaylistFirstTrackCoverAsync(long playlistId, CancellationToken ct = default)
    {
        if (playlistId <= 0) return null;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/v6/playlist/detail", new { id = playlistId, n = 1, s = 0 }, ct);
            if (doc.RootElement.TryGetProperty("playlist", out var pl) &&
                pl.TryGetProperty("tracks", out var tracks) &&
                tracks.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in tracks.EnumerateArray())
                {
                    if (t.TryGetProperty("al", out var al) &&
                        al.TryGetProperty("picUrl", out var pic) &&
                        pic.ValueKind == JsonValueKind.String)
                    {
                        var url = EnsureHttps(pic.GetString() ?? string.Empty);
                        if (!string.IsNullOrEmpty(url))
                            return url;
                    }
                    break;
                }
            }
        }
        catch { }
        return null;
    }

    /// <summary>获取当前登录网易云账号收藏的专辑列表。</summary>
    public async Task<List<AlbumItem>> GetCollectedAlbumsAsync(int limit = 50, CancellationToken ct = default)
    {
        var list = new List<AlbumItem>();
        if (!CurrentUser.IsLoggedIn) return list;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/album/sublist", new { limit, offset = 0, total = true }, ct);
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    long id = item.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var aid) ? aid : 0;
                    string name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    if (id <= 0 || string.IsNullOrEmpty(name)) continue;

                    string artist = string.Empty;
                    if (item.TryGetProperty("artists", out var ars) && ars.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in ars.EnumerateArray())
                        {
                            if (a.TryGetProperty("name", out var an))
                            {
                                artist = an.GetString() ?? string.Empty;
                                break;
                            }
                        }
                    }

                    list.Add(new AlbumItem
                    {
                        Id = id,
                        Source = MusicSource.Netease,
                        Name = name,
                        ArtistName = artist,
                        CoverUrl = EnsureHttps(item.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : ""),
                        Size = item.TryGetProperty("size", out var sEl) && sEl.TryGetInt32(out var sz) ? sz : 0,
                        PublishTimeMs = item.TryGetProperty("subTime", out var st) && st.TryGetInt64(out var ms) ? ms : 0
                    });
                }
            }
        }
        catch { }
        return list;
    }

    public async Task<List<TrackItem>> GetPersonalizedNewSongsAsync(int limit = 10, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/personalized/newsong", new { type = "recommend", limit, areaId = 0 }, ct);
            if (doc.RootElement.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("song", out var song) && song.ValueKind == JsonValueKind.Object)
                    {
                        var track = ParseTrack(song, idx++);
                        if (string.IsNullOrEmpty(track.CoverUrl) && item.TryGetProperty("picUrl", out var pic))
                            track.CoverUrl = EnsureHttps(pic.GetString() ?? "");
                        list.Add(track);
                    }
                }
            }
        }
        catch { }
        return list;
    }

    public async Task<HashSet<long>> GetLikedSongIdsAsync(long userId, CancellationToken ct = default)
    {
        var ids = new HashSet<long>();
        if (userId <= 0)
            return ids;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/song/like/get", new { uid = userId }, ct);
            if (doc.RootElement.TryGetProperty("ids", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Number)
                        ids.Add(el.GetInt64());
                }
            }
        }
        catch { }

        return ids;
    }

    /// <summary>听歌统计：账号等级 + 累计听歌首数（需登录）。</summary>
    public async Task<(int Level, int ListenSongs)> GetListenStatsAsync(CancellationToken ct = default)
    {
        int level = 0;
        int listenSongs = 0;

        // user/detail 单次请求同时返回 listenSongs 与 level，省掉一次串行网络往返
        if (CurrentUser.UserId > 0)
        {
            try
            {
                using var doc = await PostWeApiAsync($"/weapi/v1/user/detail/{CurrentUser.UserId}", new { }, ct);
                if (doc.RootElement.TryGetProperty("listenSongs", out var ls) && ls.ValueKind == JsonValueKind.Number)
                    listenSongs = ls.GetInt32();

                if (doc.RootElement.TryGetProperty("level", out var lv2) && lv2.ValueKind == JsonValueKind.Number)
                    level = lv2.GetInt32();
            }
            catch { }
        }

        if (level == 0)
        {
            try
            {
                using var doc = await PostWeApiAsync("/weapi/user/level", new { }, ct);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("level", out var lv) && lv.ValueKind == JsonValueKind.Number)
                {
                    level = lv.GetInt32();
                }
            }
            catch { }
        }

        return (level, listenSongs);
    }

    /// <summary>听歌排行：week=false 全部时间 / true 最近一周，按播放次数降序（需登录）。</summary>
    public async Task<List<(TrackItem Track, int PlayCount)>> GetListenRankAsync(int take = 30, bool week = false, CancellationToken ct = default)
    {
        var result = new List<(TrackItem Track, int PlayCount)>();
        if (CurrentUser.UserId <= 0)
            return result;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/v1/play/record", new
            {
                uid = CurrentUser.UserId,
                type = week ? 1 : 0,
                limit = take,
                offset = 0,
                total = true
            }, ct);

            if (doc.RootElement.TryGetProperty(week ? "weekData" : "allData", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (var el in arr.EnumerateArray())
                {
                    if (!el.TryGetProperty("song", out var song) || song.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!el.TryGetProperty("playCount", out var pc) || pc.ValueKind != JsonValueKind.Number)
                        continue;

                    var track = ParseTrack(song, index++);
                    if (track.Id <= 0)
                        continue;

                    result.Add((track, pc.GetInt32()));
                }
            }
        }
        catch
        {
        }

        return result.OrderByDescending(r => r.PlayCount).ToList();
    }

    public async Task<bool> ToggleLikeSongAsync(long songId, bool like, CancellationToken ct = default)
    {
        try
        {
            using var doc = await PostWeApiAsync("/weapi/radio/like", new
            {
                alg = "itembased",
                trackId = songId,
                like,
                time = "3"
            }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch
        {
            return false;
        }
    }

    public async Task<List<TrackItem>> GetPersonalFmAsync(CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        try
        {
            using var doc = await PostWeApiAsync("/weapi/v1/radio/get", new { }, ct);
            if (doc.RootElement.TryGetProperty("data", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in arr.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Object)
                        list.Add(ParseTrack(s, idx++));
                }
            }
        }
        catch { }

        // Fallback to personalized new songs if guest/unlogged FM returns empty
        if (list.Count == 0)
            return await GetPersonalizedNewSongsAsync(10, ct);

        return list;
    }

    public async Task<List<TrackItem>> GetDailyRecommendSongsAsync(CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        using var doc = await PostWeApiAsync("/weapi/v3/discovery/recommend/songs", new { }, ct);
        if (doc.RootElement.TryGetProperty("data", out var data) &&
            data.TryGetProperty("dailySongs", out var songs) &&
            songs.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var s in songs.EnumerateArray())
            {
                list.Add(ParseTrack(s, idx++));
            }
        }
        return list;
    }

    public async Task<List<TrackItem>> GetPlaylistTracksAsync(long playlistId, CancellationToken ct = default)
    {
        using var doc = await PostWeApiAsync("/weapi/v6/playlist/detail", new { id = playlistId, n = 1000, s = 8 }, ct);
        if (!doc.RootElement.TryGetProperty("playlist", out var pl))
            return [];

        var trackIds = new List<long>();
        if (pl.TryGetProperty("trackIds", out var idsArr) && idsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in idsArr.EnumerateArray())
            {
                if (el.TryGetProperty("id", out var idEl))
                    trackIds.Add(idEl.GetInt64());
            }
        }

        if (trackIds.Count == 0 && pl.TryGetProperty("tracks", out var directTracks) && directTracks.ValueKind == JsonValueKind.Array)
        {
            var direct = new List<TrackItem>();
            int idx = 1;
            foreach (var t in directTracks.EnumerateArray())
                direct.Add(ParseTrack(t, idx++));
            return direct;
        }

        // Fetch all tracks in parallel batches of 500 for fast loading even on 1000+ song playlists
        const int batchSize = 500;
        var batches = new List<List<long>>();
        for (int i = 0; i < trackIds.Count; i += batchSize)
            batches.Add(trackIds.Skip(i).Take(batchSize).ToList());

        var batchTasks = batches.Select(async batch =>
        {
            var list = new List<TrackItem>(batch.Count);
            var cParam = "[" + string.Join(",", batch.Select(id => $"{{\"id\":{id}}}")) + "]";
            using var detailDoc = await PostWeApiAsync("/weapi/v3/song/detail", new { c = cParam }, ct);
            if (detailDoc.RootElement.TryGetProperty("songs", out var songsArr) && songsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in songsArr.EnumerateArray())
                {
                    list.Add(ParseTrack(s, 0));
                }
            }
            return list;
        }).ToList();

        var batchResults = await Task.WhenAll(batchTasks);
        var result = new List<TrackItem>(trackIds.Count);
        int index = 1;
        foreach (var part in batchResults)
        {
            foreach (var t in part)
            {
                t.Index = index++;
                result.Add(t);
            }
        }

        return result;
    }

    public async Task<string> GetArtistFullDescAsync(long artistId, string fallbackBrief, CancellationToken ct = default)
    {
        if (artistId <= 0) return fallbackBrief;
        try
        {
            using var doc = await PostWeApiAsync("/weapi/artist/desc", new { id = artistId }, ct);
            var sb = new System.Text.StringBuilder();

            if (doc.RootElement.TryGetProperty("briefDesc", out var briefEl) && briefEl.ValueKind == JsonValueKind.String)
            {
                var b = briefEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(b))
                    sb.AppendLine(b);
            }

            if (doc.RootElement.TryGetProperty("introduction", out var introArr) && introArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in introArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var ti = item.TryGetProperty("ti", out var tiEl) ? tiEl.GetString()?.Trim() : null;
                    var txt = item.TryGetProperty("txt", out var txtEl) ? txtEl.GetString()?.Trim() : null;
                    if (!string.IsNullOrEmpty(ti) && !string.IsNullOrEmpty(txt))
                    {
                        sb.AppendLine();
                        sb.AppendLine($"【{ti}】");
                        sb.AppendLine(txt);
                    }
                }
            }

            var full = sb.ToString().Trim();
            return string.IsNullOrEmpty(full) ? fallbackBrief : full;
        }
        catch
        {
            return fallbackBrief;
        }
    }

    public async Task<List<AlbumItem>> GetArtistAlbumsAsync(long artistId, int limit = 15, CancellationToken ct = default)
    {
        var list = new List<AlbumItem>();
        if (artistId <= 0) return list;
        try
        {
            using var doc = await PostWeApiAsync($"/weapi/artist/albums/{artistId}", new
            {
                limit,
                offset = 0,
                total = true
            }, ct);

            if (doc.RootElement.TryGetProperty("hotAlbums", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    list.Add(new AlbumItem
                    {
                        Id = a.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0,
                        Name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "",
                        CoverUrl = EnsureHttps(a.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : ""),
                        Size = a.TryGetProperty("size", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt32() : 0,
                        PublishTimeMs = a.TryGetProperty("publishTime", out var ptEl) && ptEl.ValueKind == JsonValueKind.Number ? ptEl.GetInt64() : 0
                    });
                }
            }
        }
        catch { }
        return list;
    }

    public async Task<long> SearchAlbumIdByNameAsync(string albumName, string? artistHint = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(albumName)) return 0;
        try
        {
            var query = string.IsNullOrWhiteSpace(artistHint) ? albumName.Trim() : $"{albumName.Trim()} {artistHint.Trim()}";
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = query,
                type = 10,
                limit = 3,
                offset = 0
            }, ct);

            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("albums", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("id", out var aidEl) && aidEl.ValueKind == JsonValueKind.Number)
                        return aidEl.GetInt64();
                }
            }
        }
        catch { }
        return 0;
    }

    public async Task<(string AlbumName, string CoverUrl, string ArtistName, List<TrackItem> Tracks)> GetAlbumTracksAsync(long albumId, CancellationToken ct = default)
    {
        try
        {
            using var doc = await PostWeApiAsync($"/weapi/v1/album/{albumId}", new { }, ct);
            string albumName = string.Empty;
            string cover = string.Empty;
            string artist = string.Empty;

            if (doc.RootElement.TryGetProperty("album", out var al) && al.ValueKind == JsonValueKind.Object)
            {
                albumName = al.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                cover = EnsureHttps(al.TryGetProperty("picUrl", out var pEl) ? pEl.GetString() ?? "" : "");
                if (al.TryGetProperty("artist", out var art) && art.ValueKind == JsonValueKind.Object &&
                    art.TryGetProperty("name", out var an))
                    artist = an.GetString() ?? "";
            }

            var tracks = new List<TrackItem>();
            if (doc.RootElement.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in songs.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Object)
                    {
                        var t = ParseTrack(s, idx++);
                        if (string.IsNullOrEmpty(t.CoverUrl)) t.CoverUrl = cover;
                        tracks.Add(t);
                    }
                }
            }
            return (albumName, cover, artist, tracks);
        }
        catch
        {
            return (string.Empty, string.Empty, string.Empty, []);
        }
    }

    public async Task<SearchSuggestResult> GetSearchSuggestAsync(string keyword, CancellationToken ct = default)
    {
        var result = new SearchSuggestResult();
        if (string.IsNullOrWhiteSpace(keyword)) return result;

        try
        {
            using var doc = await PostWeApiAsync("/weapi/search/suggest/web", new
            {
                s = keyword.Trim()
            }, ct);

            if (!doc.RootElement.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object)
                return result;

            if (res.TryGetProperty("artists", out var arts) && arts.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arts.EnumerateArray().Take(4))
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var avatar = EnsureHttps(
                        a.TryGetProperty("img1v1Url", out var p1) ? p1.GetString() ?? "" :
                        a.TryGetProperty("picUrl", out var p2) ? p2.GetString() ?? "" : "");
                    var id = a.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
                    if (!string.IsNullOrEmpty(name))
                    {
                        result.Artists.Add(new ArtistSuggestion { Id = id, Name = name, AvatarUrl = avatar });
                        if (result.Keywords.Count < 4) result.Keywords.Add(name);
                    }
                }
            }

            if (res.TryGetProperty("songs", out var songs) && songs.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in songs.EnumerateArray().Take(4))
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    var t = ParseTrack(s, idx++);
                    result.Songs.Add(t);
                    if (result.Keywords.Count < 4 && !result.Keywords.Contains(t.Name))
                        result.Keywords.Add(t.Name);
                }
            }

            // 网易云 /weapi/search/suggest/web 的 songs 节点不返回封面 picUrl，顺手用单次批量详情补齐这 ≤4 首的真实封面
            var missingCoverIds = result.Songs.Where(s => s.Id > 0 && string.IsNullOrEmpty(s.CoverUrl)).Select(s => s.Id).ToList();
            if (missingCoverIds.Count > 0 && !ct.IsCancellationRequested)
            {
                try
                {
                    var cParam = "[" + string.Join(",", missingCoverIds.Select(id => $"{{\"id\":{id}}}")) + "]";
                    using var detailDoc = await PostWeApiAsync("/weapi/v3/song/detail", new { c = cParam }, ct);
                    if (detailDoc.RootElement.TryGetProperty("songs", out var detailArr) && detailArr.ValueKind == JsonValueKind.Array)
                    {
                        var byId = new Dictionary<long, TrackItem>();
                        foreach (var ds in detailArr.EnumerateArray())
                        {
                            var parsed = ParseTrack(ds, 0);
                            if (parsed.Id > 0) byId[parsed.Id] = parsed;
                        }
                        foreach (var song in result.Songs)
                        {
                            if (byId.TryGetValue(song.Id, out var full))
                            {
                                if (!string.IsNullOrEmpty(full.CoverUrl)) song.CoverUrl = full.CoverUrl;
                                if (song.DurationMs <= 0 && full.DurationMs > 0) song.DurationMs = full.DurationMs;
                                if (string.IsNullOrEmpty(song.Album) && !string.IsNullOrEmpty(full.Album)) song.Album = full.Album;
                            }
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        return result;
    }

    public async Task<bool> ToggleFollowArtistAsync(long artistId, bool follow, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || artistId <= 0)
            return false;
        try
        {
            var path = follow ? "/weapi/artist/sub" : "/weapi/artist/unsub";
            using var doc = await PostWeApiAsync(path, new
            {
                artistId,
                artistIds = $"[{artistId}]"
            }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch
        {
            return false;
        }
    }

    public async Task<(long ArtistId, string Name, string AvatarUrl, string BriefDesc, bool IsFollowed, List<TrackItem> HotSongs)> GetArtistDetailAsync(long artistId, string fallbackName, CancellationToken ct = default)
    {
        long targetId = artistId;
        if (targetId <= 0 && !string.IsNullOrWhiteSpace(fallbackName))
        {
            targetId = await SearchArtistIdByNameAsync(fallbackName, ct);
        }
        if (targetId <= 0)
            return (0, fallbackName, string.Empty, string.Empty, false, []);

        try
        {
            using var doc = await PostWeApiAsync($"/weapi/v1/artist/{targetId}", new { }, ct);
            string name = fallbackName;
            string avatar = string.Empty;
            string brief = string.Empty;
            bool followed = false;

            if (doc.RootElement.TryGetProperty("artist", out var art) && art.ValueKind == JsonValueKind.Object)
            {
                if (art.TryGetProperty("name", out var nEl) && nEl.GetString() is string n && !string.IsNullOrEmpty(n))
                    name = n;
                if (art.TryGetProperty("picUrl", out var pEl) && pEl.GetString() is string p)
                    avatar = EnsureHttps(p);
                else if (art.TryGetProperty("img1v1Url", out var p2El) && p2El.GetString() is string p2)
                    avatar = EnsureHttps(p2);
                if (art.TryGetProperty("briefDesc", out var bEl) && bEl.GetString() is string b)
                    brief = b.Replace("\r", " ").Replace("\n", " ").Trim();
                if (art.TryGetProperty("followed", out var fEl) && (fEl.ValueKind == JsonValueKind.True || fEl.ValueKind == JsonValueKind.False))
                    followed = fEl.GetBoolean();
            }

            var songs = new List<TrackItem>();
            if (doc.RootElement.TryGetProperty("hotSongs", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var s in arr.EnumerateArray())
                {
                    if (s.ValueKind == JsonValueKind.Object)
                        songs.Add(ParseTrack(s, idx++));
                }
            }

            return (targetId, name, avatar, brief, followed, songs);
        }
        catch
        {
            return (targetId, fallbackName, string.Empty, string.Empty, false, []);
        }
    }

    private async Task<long> SearchArtistIdByNameAsync(string artistName, CancellationToken ct)
    {
        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = artistName.Trim(),
                type = 100,
                limit = 3,
                offset = 0
            }, ct);

            if (doc.RootElement.TryGetProperty("result", out var res) &&
                res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("artists", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in arr.EnumerateArray())
                {
                    if (a.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number)
                        return idEl.GetInt64();
                }
            }
        }
        catch { }
        return 0;
    }

    public async Task<List<TrackItem>> SearchSongsAsync(string keyword, int limit = 40, CancellationToken ct = default)
    {
        var list = new List<TrackItem>();
        if (string.IsNullOrWhiteSpace(keyword))
            return list;

        var kw = keyword.Trim();

        // Try eapi cloudsearch first (most reliable on PC client protocol)
        try
        {
            using var doc = await PostEApiAsync("/api/cloudsearch/pc", new
            {
                s = kw,
                type = 1,
                limit,
                offset = 0,
                total = true
            }, ct);

            if (TryExtractSearchSongs(doc.RootElement, list) && list.Count > 0)
                return list;
        }
        catch { }

        // Fallback 1: weapi cloudsearch/get/web
        try
        {
            using var doc = await PostWeApiAsync("/weapi/cloudsearch/get/web", new
            {
                s = kw,
                type = "1",
                limit = limit.ToString(),
                offset = "0",
                total = "true"
            }, ct);

            if (TryExtractSearchSongs(doc.RootElement, list) && list.Count > 0)
                return list;
        }
        catch { }

        // Fallback 2: classic weapi search/get
        try
        {
            using var doc = await PostWeApiAsync("/weapi/search/get", new
            {
                s = kw,
                type = "1",
                limit = limit.ToString(),
                offset = "0"
            }, ct);

            TryExtractSearchSongs(doc.RootElement, list);
        }
        catch { }

        return list;
    }

    private static bool TryExtractSearchSongs(JsonElement root, List<TrackItem> output)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return false;

        if (root.TryGetProperty("result", out var res) &&
            res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("songs", out var songs) &&
            songs.ValueKind == JsonValueKind.Array)
        {
            int idx = 1;
            foreach (var s in songs.EnumerateArray())
            {
                if (s.ValueKind == JsonValueKind.Object)
                    output.Add(ParseTrack(s, idx++));
            }
            return true;
        }
        return false;
    }

    #endregion

    #region Song URL & Lyrics

    public async Task<(string? Url, string? Level, long Size)> GetSongUrlAsync(long songId, AudioQuality quality, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        long revision;
        long userId;
        string cacheKey;
        lock (_urlCacheLock)
        {
            revision = _sessionRevision;
            userId = CurrentUser.UserId;
            cacheKey = $"{revision}_{userId}_{songId}_{quality}";
            if (_urlCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow)
                return (cached.Url, cached.Level, cached.Size);
        }

        var result = await FetchSongUrlCoreAsync(songId, quality, ct);
        ct.ThrowIfCancellationRequested();
        lock (_urlCacheLock)
        {
            if (revision != _sessionRevision || userId != CurrentUser.UserId)
                throw new OperationCanceledException("网易云账号已切换，请重新播放。", ct);
            if (!string.IsNullOrEmpty(result.Url))
            {
                if (_urlCache.Count > 30) _urlCache.Clear();
                _urlCache[cacheKey] = (result.Url, result.Level, result.Size, DateTime.UtcNow.AddMinutes(12));
            }
        }
        return result;
    }

    private async Task<(string? Url, string? Level, long Size)> FetchSongUrlCoreAsync(long songId, AudioQuality quality, CancellationToken ct = default)
    {
        HttpRequestException? lastNetworkError = null;
        bool receivedResponse = false;
        var level = quality.ToApiLevel();
        // Prefer universally supported MP3 for Standard/Higher/ExHigh (FLAC for Lossless/HiRes/Spatial/Master)
        var encodeType = (quality is AudioQuality.Lossless or AudioQuality.HiRes or AudioQuality.Spatial or AudioQuality.Master)
            ? "flac"
            : "mp3";

        // 1. Try eapi v1 with requested quality (if SVIP tier like jymaster/jyeffect is unavailable, gracefully step down)
        var levelChain = quality switch
        {
            AudioQuality.Master => new[] { ("jymaster", "flac"), ("hires", "flac"), ("lossless", "flac") },
            AudioQuality.Spatial => new[] { ("jyeffect", "flac"), ("lossless", "flac") },
            AudioQuality.HiRes => new[] { ("hires", "flac"), ("lossless", "flac") },
            _ => new[] { (level, encodeType) }
        };

        foreach (var (tryLevel, tryEnc) in levelChain)
        {
            try
            {
                using var doc = await PostEApiAsync("/api/song/enhance/player/url/v1", new
                {
                    ids = $"[{songId}]",
                    level = tryLevel,
                    encodeType = tryEnc
                }, ct);

                receivedResponse = true;
                var parsed = ExtractSongUrl(doc.RootElement, songId);
                if (!string.IsNullOrEmpty(parsed.Url))
                    return parsed;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
            { lastNetworkError = new HttpRequestException("网易云取播放地址超时。", ex); }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException ex) { lastNetworkError = ex; }
            catch { }
        }

        // 2. Fallback to weapi v1 with requested quality
        try
        {
            using var doc = await PostWeApiAsync("/weapi/song/enhance/player/url/v1", new
            {
                ids = $"[{songId}]",
                level,
                encodeType = "mp3"
            }, ct);

            receivedResponse = true;
            var parsed = ExtractSongUrl(doc.RootElement, songId);
            if (!string.IsNullOrEmpty(parsed.Url))
                return parsed;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
        { lastNetworkError = new HttpRequestException("网易云取播放地址超时。", ex); }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException ex) { lastNetworkError = ex; }
        catch { }

        // 3. Fallback to classic player/url endpoint (best compatibility for guest & non-VIP accounts, pure MP3)
        foreach (int br in new[] { 320000, 128000 })
        {
            try
            {
                using var doc = await PostWeApiAsync("/weapi/song/enhance/player/url", new
                {
                    ids = $"[{songId}]",
                    br
                }, ct);

                receivedResponse = true;
                var parsed = ExtractSongUrl(doc.RootElement, songId);
                if (!string.IsNullOrEmpty(parsed.Url))
                    return parsed;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
            { lastNetworkError = new HttpRequestException("网易云取播放地址超时。", ex); }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException ex) { lastNetworkError = ex; }
            catch { }
        }

        // 4. Final fallback: standard level via weapi v1
        if (quality != AudioQuality.Standard)
        {
            try
            {
                using var doc = await PostWeApiAsync("/weapi/song/enhance/player/url/v1", new
                {
                    ids = $"[{songId}]",
                    level = "standard",
                    encodeType = "mp3"
                }, ct);

                receivedResponse = true;
                var parsed = ExtractSongUrl(doc.RootElement, songId);
                if (!string.IsNullOrEmpty(parsed.Url))
                    return parsed;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && ex.InnerException is TimeoutException)
            { lastNetworkError = new HttpRequestException("网易云取播放地址超时。", ex); }
            catch (OperationCanceledException) { throw; }
            catch (HttpRequestException ex) { lastNetworkError = ex; }
            catch { }
        }

        if (!receivedResponse && lastNetworkError != null) throw lastNetworkError;
        return (null, null, 0);
    }

    public Task<string?> DownloadAudioToTempFileAsync(string url, long songId, CancellationToken ct = default)
        => AudioCompatibilityBuffer.FetchAsync(_http, url, ct);

    private static (string? Url, string? Level, long Size) ExtractSongUrl(JsonElement root, long expectedSongId)
    {
        if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || CloudNumber(item, "id") != expectedSongId) continue;
                if (item.TryGetProperty("freeTrialInfo", out var trial) && trial.ValueKind != JsonValueKind.Null &&
                    !(trial.ValueKind == JsonValueKind.String && (string.IsNullOrEmpty(trial.GetString()) || trial.GetString() == "null"))) continue;
                var url = item.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                var lvl = item.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                var size = item.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                if (string.IsNullOrWhiteSpace(lvl) && item.TryGetProperty("br", out var brEl) && brEl.TryGetInt32(out var br) && br > 0)
                {
                    lvl = br >= 900000 ? "lossless" : br >= 300000 ? "exhigh" : br >= 180000 ? "higher" : "standard";
                }
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
                {
                    // Keep original scheme (http/https) for maximum compatibility
                    return (url, lvl, size);
                }
            }
        }
        return (null, null, 0);
    }

    public async Task<bool> ScrobbleTrackAsync(long songId, long sourceId, int playedSeconds, CancellationToken ct = default)
    {
        if (!CurrentUser.IsLoggedIn || songId <= 0 || playedSeconds < 10)
            return false;

        try
        {
            var logs = new[]
            {
                new
                {
                    action = "play",
                    json = new
                    {
                        download = 0,
                        end = "playend",
                        id = songId,
                        sourceId = sourceId > 0 ? sourceId.ToString() : "",
                        time = playedSeconds,
                        type = "song",
                        wifi = 0,
                        source = "list"
                    }
                }
            };

            var logsJson = JsonSerializer.Serialize(logs);
            using var doc = await PostWeApiAsync("/weapi/feedback/weblog", new { logs = logsJson }, ct);
            return doc.RootElement.TryGetProperty("code", out var c) && c.GetInt32() == 200;
        }
        catch
        {
            return false;
        }
    }

    public async Task<List<LyricLine>> GetLyricsAsync(long songId, CancellationToken ct = default)
    {
        try
        {
            using var doc = await PostWeApiAsync("/weapi/song/lyric", new
            {
                id = songId,
                lv = -1,
                kv = -1,
                tv = -1
            }, ct);

            string? lrc = null;
            string? tlyric = null;
            if (doc.RootElement.TryGetProperty("lrc", out var lrcObj) && lrcObj.TryGetProperty("lyric", out var lEl))
                lrc = lEl.GetString();
            if (doc.RootElement.TryGetProperty("tlyric", out var tObj) && tObj.TryGetProperty("lyric", out var tEl))
                tlyric = tEl.GetString();

            return LrcParser.Parse(lrc, tlyric);
        }
        catch
        {
            return [];
        }
    }

    #endregion

    private static TrackItem ParseTrack(JsonElement el, int index)
    {
        var artists = new List<string>();
        var artistRefs = new List<ArtistRef>();
        long primaryArtistId = 0;
        string primaryArtistName = string.Empty;

        JsonElement arSource = default;
        bool hasAr = (el.TryGetProperty("ar", out arSource) && arSource.ValueKind == JsonValueKind.Array)
                     || (el.TryGetProperty("artists", out arSource) && arSource.ValueKind == JsonValueKind.Array);

        if (hasAr)
        {
            foreach (var a in arSource.EnumerateArray())
            {
                if (a.TryGetProperty("name", out var an) && an.GetString() is string s && !string.IsNullOrEmpty(s))
                {
                    long aid = a.TryGetProperty("id", out var artistIdEl) && artistIdEl.ValueKind == JsonValueKind.Number ? artistIdEl.GetInt64() : 0;
                    artists.Add(s);
                    artistRefs.Add(new ArtistRef { Id = aid, Name = s });
                    if (primaryArtistId == 0 && aid > 0)
                    {
                        primaryArtistId = aid;
                        primaryArtistName = s;
                    }
                }
            }
            for (int i = 0; i < artistRefs.Count - 1; i++)
                artistRefs[i].HasTrailingSeparator = true;
        }

        long albumId = 0;
        string albumName = "";
        string coverUrl = "";
        if (el.TryGetProperty("al", out var al) && al.ValueKind == JsonValueKind.Object)
        {
            albumId = al.TryGetProperty("id", out var aidEl) && aidEl.ValueKind == JsonValueKind.Number ? aidEl.GetInt64() : 0;
            albumName = al.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
            coverUrl = EnsureHttps(al.TryGetProperty("picUrl", out var p) ? p.GetString() ?? "" : "");
        }
        else if (el.TryGetProperty("album", out var al2) && al2.ValueKind == JsonValueKind.Object)
        {
            albumId = al2.TryGetProperty("id", out var aidEl2) && aidEl2.ValueKind == JsonValueKind.Number ? aidEl2.GetInt64() : 0;
            albumName = al2.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "";
            coverUrl = EnsureHttps(al2.TryGetProperty("picUrl", out var p) ? p.GetString() ?? "" : "");
        }

        long dt = 0;
        if (el.TryGetProperty("dt", out var dtEl) && dtEl.ValueKind == JsonValueKind.Number)
            dt = dtEl.GetInt64();
        else if (el.TryGetProperty("duration", out var durEl) && durEl.ValueKind == JsonValueKind.Number)
            dt = durEl.GetInt64();

        return new TrackItem
        {
            Id = el.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0,
            Name = el.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "",
            Artists = string.Join(" / ", artists),
            PrimaryArtistId = primaryArtistId,
            PrimaryArtistName = string.IsNullOrEmpty(primaryArtistName) ? artists.FirstOrDefault() ?? "" : primaryArtistName,
            ArtistList = artistRefs,
            AlbumId = albumId,
            Album = albumName,
            CoverUrl = coverUrl,
            DurationMs = dt,
            Fee = el.TryGetProperty("fee", out var feeEl) && feeEl.ValueKind == JsonValueKind.Number ? feeEl.GetInt32() : 0,
            Index = index
        };
    }

    public static string EnsureHttps(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return string.Empty;
        return url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + url[7..]
            : url;
    }

    public void Dispose()
    {
        _http.Dispose();
    }
}
