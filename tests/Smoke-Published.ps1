param([Parameter(Mandatory=$true)][string]$Executable)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $Executable).Path
if ([IO.Path]::GetFileName($exe) -ne 'PureTune.exe') { throw 'Expected PureTune.exe.' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$profile = Join-Path $root ('artifacts/publish-smoke/' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($profile) | Out-Null
[IO.File]::WriteAllText((Join-Path $profile 'settings.json'), '{"CloseToTray":false,"DesktopLyricsOnMinimize":false}')
$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.WorkingDirectory = [IO.Path]::GetDirectoryName($exe)
$start.UseShellExecute = $false
$start.Environment['PURETUNE_DATA_DIR'] = $profile
foreach ($key in 'HTTP_PROXY','HTTPS_PROXY','ALL_PROXY') { $start.Environment[$key] = 'http://127.0.0.1:9' }
$start.Environment['NO_PROXY'] = ''
$process = [Diagnostics.Process]::Start($start)
try {
    $null = $process.WaitForInputIdle(25000)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (!$process.HasExited -and $timer.Elapsed.TotalSeconds -lt 25) {
        $process.Refresh()
        if ($process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle -like '*PureTune*') { break }
        [Threading.Thread]::Sleep(100)
    }
    if ($process.HasExited -or $process.MainWindowHandle -eq [IntPtr]::Zero -or $process.MainWindowTitle -notlike '*PureTune*') {
        throw 'The published player did not open its main window.'
    }
    # Give WebView2 a brief moment to initialize before closing cleanly
    [Threading.Thread]::Sleep(1500)
    if (!$process.CloseMainWindow() -or !$process.WaitForExit(15000) -or $process.ExitCode -ne 0) {
        throw "The published player did not close normally (HasExited=$($process.HasExited), ExitCode=$($process.ExitCode))."
    }
    if (Test-Path -LiteralPath (Join-Path $profile 'crash.log')) { throw "A crash log exists in ${profile}" }
    if (!(Test-Path -LiteralPath (Join-Path $profile 'settings.json'))) { throw 'The isolated profile did not retain settings.json.' }
    "PASS: $exe opened and closed its window cleanly with CloseToTray=false and no crash log. Isolated profile: $profile"
} finally {
    if (!$process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $process.Dispose()
}
