# Mixed playlist library checks

Run independently from the repository root:

```powershell
dotnet run --project tests/LibraryChecks/LibraryChecks.csproj -c Release
```

If only .NET 11 is installed, permit runtime roll-forward in this shell:

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project tests/LibraryChecks/LibraryChecks.csproj -c Release
```

The project source-links only the models, identity, paths and store. It does not reference or build the main WPF project, and its build artifacts stay under this test directory. Every store uses an explicitly injected path in a uniquely named temporary directory. Tests never load a real account or default profile. The directory is removed after the run, including when an assertion fails.

## Public API

Namespace: `CloudLitePlayer.Services`.

```csharp
public sealed record MixedPlaylist(Guid Id, string Name, IReadOnlyList<TrackItem> Tracks);
public sealed class MixedPlaylistStore
{
    public const int MaxNameLength = 80;
    public MixedPlaylistStore(string? path = null);
    public IReadOnlyList<MixedPlaylist> List();
    public IReadOnlyList<MixedPlaylist> Read();
    public Guid Create(string name, TrackItem? firstTrack = null);
    public void Rename(Guid id, string name);
    public void Delete(Guid id);
    public bool AddTrack(Guid id, TrackItem track);
    public bool RemoveTrack(Guid id, TrackItem track);
}
```

`Create(name, track)` commits creation and the first song together. `List` and `Read` return detached snapshots. Mutable TrackItem objects in a snapshot do not change the store until an explicit mutation. Duplicate AddTrack and missing-song RemoveTrack return false without rewriting the document. Missing playlists throw KeyNotFoundException. Invalid names or tracks throw ArgumentException (including ArgumentNullException).

Names are trimmed, use 1–80 UTF-16 code units, reject control characters, and are unique under OrdinalIgnoreCase comparison. Song identities match the shared `TrackKey.From` contract: source, QQ trimmed case-sensitive songmid, or positive Netease Id plus CloudOwnerId. Validation and deduplication construct the stable composite key directly, avoiding allocation of TrackItem and artist lists. QQ tracks without songmid are rejected even when they have a numeric ID; QQ CloudOwnerId must be zero. Process-local fallback identities are never stored. Durations must be nonnegative and no greater than `long.MaxValue / TimeSpan.TicksPerMillisecond`, so the restored DurationText is representable.

The default file is `mixed-playlists.json` under AppPaths.DataDirectory (normally `%APPDATA%/CloudLitePlayer`, or an explicitly configured absolute PURETUNE_DATA_DIR). A constructor path overrides this location for isolation/testing. Call the synchronous operations on a background thread in the UI.

## Storage and failure behavior

Each mutation takes an OS file-share lock on a persistent sibling `.lock` file, rereads current data, applies one mutation, flushes a same-directory temporary file to disk, then uses File.Replace (or first-file File.Move). Cooperating instances/processes therefore cannot overwrite each other's stale snapshots. Locks are released by the OS if a process exits. Lock acquisition has a five-second timeout. A transient Windows sharing/lock/replace-removal error is retried for at most one second; persistent failures propagate. There is no delete-before-replace fallback. The empty lock file is intentional and must not be manually deleted while writers run.

Reads do not create directories or files. A missing document is an empty library. Empty, corrupt, unsupported-version, unknown-field, duplicate-field, missing-required-field and invalid/duplicate-identity documents report InvalidDataException and remain byte-for-byte untouched. No recovery writes happen automatically. I/O and access errors propagate to the UI. The implementation targets local Windows filesystem atomic replacement; it does not claim to coordinate third-party editors that ignore the lock, aliases/symlinks to the same destination, network filesystems or hardware power-loss behavior.

The explicit data allowlist keeps source IDs, CloudOwnerId, QQ MediaMid, title, artist IDs/mids and display names, album IDs/mids/name, duration, original Fee/VIP metadata and safe public static artwork. It excludes credentials, audio stream URLs, query strings, IsPlaying, IsLiked and Index. Public artwork accepts only HTTPS exact p1–p4.music.126.net static hash/numeric image paths and y.gtimg.cn QQ album-image paths, without userinfo, any explicit port or URI normalization tricks; query/fragment data are stripped. A public QQ album image can be rebuilt from an alphanumeric ExternalAlbumId. Other artwork URLs become empty.

## Recorded result

2026-12-10: Release run passed **115 checks** with SDK 11.0.100 and installed .NET 11 runtime using DOTNET_ROLL_FORWARD=Major. The source remains targeted to net10.0-windows, matching the application. An initial ordinary execution confirmed that this machine lacks the .NET 10 runtime; compilation succeeded.

Coverage includes CRUD, atomic create-and-add, whitespace/length/duplicate names, missing/null/invalid songs, cross-source same-number IDs, QQ mid equality, cloud-owner identity and QQ-owner rejection, direct-key agreement with playback, playback/Fee/VIP metadata roundtrip, zero and maximum safe duration formatting, invalid stored-duration byte preservation, detached snapshots, strict artwork filtering, malformed/future/extended documents, byte preservation after failed mutation, forced atomic-replace failure, temp-file cleanup, inaccessible destinations, 30 concurrent instance creates, 40 concurrent same-playlist additions, and 24 creates from two independent child processes. Child processes inherit the test shell's runtime selection and use only the injected temporary path.
