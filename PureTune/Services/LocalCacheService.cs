using System.IO;
using System.Text.Json;
using CloudLitePlayer.Models;

namespace CloudLitePlayer.Services;

public class StartupCacheData
{
    public MusicSource BrowseSource { get; set; }
    public UserProfile? User { get; set; }
    public List<PlaylistItem> UserPlaylists { get; set; } = [];
    public List<PlaylistItem> DiscoverPlaylists { get; set; } = [];
    public List<PlaylistItem> TopLists { get; set; } = [];
    public List<TrackItem> NewSongs { get; set; } = [];
    public List<long> LikedSongIds { get; set; } = [];
    public TrackItem? LastPlayedTrack { get; set; }
    public List<TrackItem> LastQueue { get; set; } = [];
    public long LastLikedPlaylistId { get; set; }
    public string LastQueueSourceName { get; set; } = string.Empty;
    public bool LastQueueIsMixed { get; set; }
}

/// <summary>Disposable UI snapshots, unlike the user-authored mixed playlist library.</summary>
public static class LocalCacheService
{
    private static readonly string Startup = Path.Combine(AppPaths.DataDirectory, "startup_cache.json");
    // Display strings (thumbnail variants, formatted durations, VIP badges) are reconstructed, not cached.
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };
    public static StartupCacheData? Load() => Read<StartupCacheData>(Startup);
    public static void Save(StartupCacheData data) => Write(Startup, data);
    public static List<TrackItem>? LoadPlaylistTracks(string cacheKey) => Read<List<TrackItem>>(Playlist(cacheKey));
    public static void SavePlaylistTracks(string cacheKey, List<TrackItem> tracks) => Write(Playlist(cacheKey), tracks);

    private static string? Playlist(string key) => !string.IsNullOrEmpty(key) && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
        ? Path.Combine(AppPaths.DataDirectory, "playlists", key + ".json") : null;

    internal static T? Read<T>(string? path) where T : class
    {
        if (path == null) return null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static void Write<T>(string? path, T value)
    {
        if (path == null) return;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) JsonSerializer.Serialize(file, value, Options);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    public static void InvalidatePlaylistTracks(string cacheKey)
    {
        try
        {
            var path = Playlist(cacheKey);
            if (path != null && File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }
}
