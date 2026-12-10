$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$source = [IO.File]::ReadAllText((Join-Path $repo 'CloudLitePlayer/MainWindow.xaml.cs'))
function Section([string] $start, [string] $end) {
    $first = $source.IndexOf($start, [StringComparison]::Ordinal)
    if ($first -lt 0) { throw "Missing playback method start: $start" }
    $last = $source.IndexOf($end, $first + $start.Length, [StringComparison]::Ordinal)
    if ($last -lt 0) { throw "Missing playback method end: $end" }
    return $source.Substring($first, $last-$first)
}
$pieces = @(
    (Section '    private bool IsMixedListView =>' '    private async Task PlayTrackAsync('),
    (Section '    private async Task PlayTrackAsync(' '    /// <summary>'),
    (Section '    private async Task PrefetchNextTrackWithSkipAsync(' '    private Task PrefetchNextTrackUrlAsync('),
    (Section '    private bool IsStaleFallback(' '    /// <summary>')
)
$body = "using CloudLitePlayer.Models;`nnamespace PlaybackOffline;`ninternal sealed partial class Coordinator`n{`n" + ($pieces -join "`n") + "`n}`n"
$destination = Join-Path $repo 'artifacts/playback-checks/ExtractedPlayback.cs'
[IO.Directory]::CreateDirectory((Split-Path $destination -Parent)) | Out-Null
[IO.File]::WriteAllText($destination, $body)
