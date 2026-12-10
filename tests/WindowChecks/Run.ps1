param(
    [string]$AppOutput = (Join-Path $PSScriptRoot '../../CloudLitePlayer/bin/Release/net10.0-windows'),
    [string]$ReviewOutput = (Join-Path $PSScriptRoot '../../artifacts/ui-review')
)
$ErrorActionPreference = 'Stop'
$AppOutput = (Resolve-Path $AppOutput).Path
if (!(Test-Path (Join-Path $AppOutput 'PureTune.dll'))) { throw 'Integrated PureTune.dll is required. This script does not build the main project.' }
$reviewPath = [System.IO.Path]::GetFullPath($ReviewOutput)
New-Item -ItemType Directory -Path $reviewPath -Force | Out-Null
$runName = 'run-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8)
$runPath = Join-Path $reviewPath $runName
$profilePath = Join-Path $runPath 'Profile'
New-Item -ItemType Directory -Path $profilePath -Force | Out-Null
$env:PURETUNE_DATA_DIR = $profilePath
$env:DOTNET_ROLL_FORWARD = 'Major'
& dotnet build (Join-Path $PSScriptRoot 'WindowChecks.csproj') -c Release "-p:AppOutput=$AppOutput" --nologo
if ($LASTEXITCODE -ne 0) { throw 'WindowChecks compilation failed.' }
$runner = Join-Path $PSScriptRoot 'bin/Release/net10.0-windows/PureTune.WindowChecks.dll'
$stageCodes = @{}
foreach ($stage in @('seed','restart')) {
    & dotnet $runner $runPath $profilePath $stage 2>&1 | Tee-Object -FilePath (Join-Path $runPath "$stage.log")
    $stageCodes[$stage] = $LASTEXITCODE
}
$allResults = foreach ($stage in @('seed','restart')) {
    $assertPath = Join-Path $runPath "assertions-$stage.json"
    if (Test-Path $assertPath) { (Get-Content -Raw $assertPath | ConvertFrom-Json).results }
    else { [pscustomobject]@{ status = 'FAIL'; assertion = "$stage process produced assertion output"; detail = "Exit code $($stageCodes[$stage]); see $stage.log" } }
}
$failed = @($allResults | Where-Object status -eq 'FAIL')
$passed = @($allResults | Where-Object status -eq 'PASS')
$summary = [ordered]@{ run = $runPath; profile = $profilePath; passed = $passed.Count; failed = $failed.Count; stageExitCodes = $stageCodes; failures = $failed }
$summary | ConvertTo-Json -Depth 10 | Set-Content -Encoding utf8 (Join-Path $runPath 'summary.json')
$runPath | Set-Content -Encoding utf8 (Join-Path $reviewPath 'latest-run.txt')
Write-Output "Review output: $runPath"
Write-Output "Assertions: $($passed.Count) passed; $($failed.Count) failed"
if ($failed.Count -gt 0 -or $stageCodes.seed -ne 0 -or $stageCodes.restart -ne 0) { exit 1 }
