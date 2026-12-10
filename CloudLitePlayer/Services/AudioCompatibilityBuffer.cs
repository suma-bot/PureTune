using System.IO;
using System.Net.Http;

namespace CloudLitePlayer.Services;

/// <summary>Last resort for BASS network-stream errors. Fetch only the provider-issued file;
/// never send account cookies over plaintext HTTP or rewrite the host to an unrelated mirror.</summary>
internal static class AudioCompatibilityBuffer
{
    public static async Task<string?> FetchAsync(HttpClient client, string url, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length != 0) return null;
        if (uri.Scheme == "http") uri = new UriBuilder(uri) { Scheme = "https", Port = uri.IsDefaultPort ? -1 : uri.Port }.Uri;
        string? partial = null;
        try
        {
            using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var directory = Path.Combine(AppPaths.DataDirectory, "stream-temp");
            Directory.CreateDirectory(directory);
            var cutoff = DateTime.UtcNow.AddMinutes(-30);
            foreach (var old in new DirectoryInfo(directory).EnumerateFiles("stream_*"))
                if (old.LastWriteTimeUtc < cutoff) TryDelete(old.FullName);
            var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
            if (ext is not (".flac" or ".ogg" or ".m4a" or ".wav" or ".mp3")) ext = ".audio";
            partial = Path.Combine(directory, $"stream_{Guid.NewGuid():N}{ext}");
            await using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                await response.Content.CopyToAsync(file, ct).ConfigureAwait(false);
                if (file.Length == 0 || (response.Content.Headers.ContentLength is long expected && file.Length != expected)) return null;
            }
            ct.ThrowIfCancellationRequested();
            var complete = partial;
            partial = null;
            return complete;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException) { return null; }
        finally { if (partial != null) TryDelete(partial); }
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
