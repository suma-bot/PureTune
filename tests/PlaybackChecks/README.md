# PlaybackChecks

Run offline Release checks (no real accounts or network):

```powershell
$env:DOTNET_ROLL_FORWARD = 'Major'
dotnet run --project tests/PlaybackChecks/PlaybackChecks.csproj -c Release --artifacts-path artifacts/playback-checks
```

The source-linked checks cover `TrackKey`, queue bookkeeping, and extracted playback/account/prefetch methods; `ManagedBass` and external API/UI edges are faked. Last run: **54 passed**. Queue microbenchmark (2,000 switches, median of 7): 1,000 tracks 4.682 ms baseline vs 0.047 ms indexed; 10,000 tracks 36.085 ms vs 0.099 ms. These are queue-bookkeeping timings, not end-to-end playback measurements. Real BASS playback requires a separate check.
