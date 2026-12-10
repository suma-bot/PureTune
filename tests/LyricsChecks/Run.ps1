$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$generated = Join-Path $PSScriptRoot 'artifacts/generated'
New-Item -ItemType Directory -Force -Path $generated | Out-Null
function GitSource([string]$path) {
    $source = & git -C $root show "11b0caa:$path"
    if ($LASTEXITCODE -ne 0) { throw "Cannot read 11b0caa:$path" }
    return ($source -join "`n")
}
function Block([string]$source, [string]$signature) {
    $start = $source.IndexOf($signature)
    if ($start -lt 0) { throw "Missing $signature" }
    $open = $source.IndexOf('{', $start)
    $depth = 1
    $end = $open + 1
    while ($depth -gt 0 -and $end -lt $source.Length) {
        if ($source[$end] -eq '{') { $depth++ }
        if ($source[$end] -eq '}') { $depth-- }
        $end++
    }
    if ($depth -ne 0) { throw "Unclosed $signature" }
    return $source.Substring($start, $end - $start)
}
function Method([string]$source, [string]$name) {
    return Block $source "    private void $name(TimeSpan pos)"
}
$baselineParser = (GitSource 'CloudLitePlayer/Services/LrcParser.cs').Replace('partial class LrcParser', 'partial class BaselineLrcParser')
Set-Content -LiteralPath (Join-Path $generated 'BaselineLrcParser.cs') -Value $baselineParser -Encoding utf8
$baselineMain = GitSource 'CloudLitePlayer/MainWindow.xaml.cs'
$currentMain = Get-Content -Raw -LiteralPath (Join-Path $root 'CloudLitePlayer/MainWindow.xaml.cs')
$prefix = @'
using System.ComponentModel;
using System.Runtime.CompilerServices;
using CloudLitePlayer.Models;
using CloudLitePlayer.Services;
namespace LyricsChecks;
'@
$baselineDesktop = GitSource 'CloudLitePlayer/DesktopLyricsWindow.xaml.cs'
$currentDesktop = Get-Content -Raw -LiteralPath (Join-Path $root 'CloudLitePlayer/DesktopLyricsWindow.xaml.cs')
$desktopSupport = @'
    private List<DesktopLyricItem> _items = [];
    private readonly LyricDisplayState _lyricDisplayState = new();
    private int _activeIndex = -1;
    private bool _showTranslation = true, _isImmersiveMode = true;
    private DateTime _manualScrollUntil = DateTime.MaxValue;
    private string _fallbackTitle = "fallback-title", _fallbackArtist = "fallback-artist";
    public bool IsVisible = true;
    public string MainText = "", TranslationText = "";
    public bool Animate;
    public int ScrollCalls;
    public int Active => _activeIndex;
    public List<DesktopLyricItem> Items => _items;
    public void SetLines(List<LyricLine> lines) {
        _items = lines.Select(l => new DesktopLyricItem { Text = l.Text, Translation = l.Translation, LineOpacity = 0.24 }).ToList();
        _activeIndex = -1;
    }
    public void ResetActive() => _activeIndex = -1;
    public void SetModes(bool immersive, bool translation, bool scroll) {
        _isImmersiveMode = immersive; _showTranslation = translation;
        _manualScrollUntil = scroll ? DateTime.MinValue : DateTime.MaxValue;
    }
    private void SetClassicDisplayText(string main, string trans, bool animate) { MainText = main; TranslationText = trans; Animate = animate; }
    private void ScrollImmersiveToCenter(int index, bool immediate) => ScrollCalls++;
'@
foreach ($entry in @(@{ Name='BaselineDesktopHarness'; Source=$baselineDesktop }, @{ Name='CurrentDesktopHarness'; Source=$currentDesktop })) {
    $item = Block $entry.Source '    public sealed class DesktopLyricItem'
    $update = Block $entry.Source '    public void UpdateActiveLine(int index, LyricLine? line)'
    Set-Content -LiteralPath (Join-Path $generated "$($entry.Name).cs") -Encoding utf8 -Value ($prefix + "`npublic sealed class $($entry.Name) {`n" + $desktopSupport + "`n" + $item + "`n" + $update + "`n}")
}
$support = @'
    private List<LyricLine> _lyrics;
    private readonly LyricDisplayState _lyricDisplayState = new();
    private int _activeLyricIndex = -1, _desktopLyricIndex = -1;
    private readonly Settings _settings = new();
    private readonly DESKTOP _desktopLyricsWindow = new();
    public DESKTOP DesktopView => _desktopLyricsWindow;
    private bool _isLyricsViewOpen = true;
    private DateTime _manualScrollUntil = DateTime.MaxValue;
    public int ScrollCalls;
    public int Active => _activeLyricIndex;
    public int DesktopIndex => _desktopLyricIndex;
    public List<LyricLine> Lines => _lyrics;
    public void SetLines(List<LyricLine> lines) { _lyrics = lines; _desktopLyricsWindow.SetLines(lines); }
    public void ResetActive() => _activeLyricIndex = -1;
    public void SetScroll(bool enabled) => _manualScrollUntil = enabled ? DateTime.MinValue : DateTime.MaxValue;
    public void SetBlur(bool enabled) {
        _settings.EnableLyricBlur = enabled;
        if (!enabled) foreach (var line in _lyrics) line.BlurRadius = 0;
    }
    public void Tick(TimeSpan pos) { UpdateActiveLyric(pos); UpdateDesktopLyricPosition(pos); }
    private void ScrollLyricToCenter(int index) => ScrollCalls++;
    private sealed class Settings { public bool EnableLyricBlur = true; public bool UltraLowMemoryMode = false; }
'@
foreach ($entry in @(@{ Name='BaselineHarness'; Source=$baselineMain }, @{ Name='CurrentHarness'; Source=$currentMain })) {
    $main = Method $entry.Source 'UpdateActiveLyric'
    $desktop = Method $entry.Source 'UpdateDesktopLyricPosition'
    $desktopType = $entry.Name.Replace('Harness', 'DesktopHarness')
    $body = $prefix + "`npublic sealed class $($entry.Name) {`n" + $support.Replace('DESKTOP', $desktopType) + "`n    public $($entry.Name)(List<LyricLine> lines) { _lyrics = lines; _desktopLyricsWindow.SetLines(lines); }`n" + $main + "`n" + $desktop + "`n}"
    Set-Content -LiteralPath (Join-Path $generated "$($entry.Name).cs") -Value $body -Encoding utf8
}
# Extract the actual baseline loop, rather than maintaining a hand-written approximation.
$method = Method $baselineMain 'UpdateActiveLyric'
$start = $method.IndexOf('        int newIndex = -1;')
$end = $method.IndexOf('        if (newIndex == _activeLyricIndex)')
if ($start -lt 0 -or $end -le $start) { throw 'Baseline lookup shape changed' }
$loop = $method.Substring($start, $end - $start).Replace('_lyrics', 'lines')
Set-Content -LiteralPath (Join-Path $generated 'BaselineTimeline.cs') -Encoding utf8 -Value ($prefix + "`npublic static class BaselineTimeline { public static int Find(List<LyricLine> lines, TimeSpan pos) {`n" + $loop + "return newIndex; } }")
$env:DOTNET_ROLL_FORWARD = 'Major'
# Keep JIT promotion from changing code halfway through the nine measurement rounds.
$env:DOTNET_TieredCompilation = '0'
& dotnet run --project (Join-Path $PSScriptRoot 'LyricsChecks.csproj') -c Release -- @args
if ($LASTEXITCODE -ne 0) { throw "LyricsChecks failed ($LASTEXITCODE)" }
