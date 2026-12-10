param([string]$Baseline = '11b0caa6adf55e55ad407634c8091d8eb913d1eb')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
function Counts($files, [bool]$before) {
    $lines = 0; $nonempty = 0
    foreach ($file in $files) {
        $text = if ($before) { @(git -C $root show "${Baseline}:$file") } else { [IO.File]::ReadAllLines((Join-Path $root $file)) }
        if ($before -and $LASTEXITCODE -ne 0) { throw "Missing baseline $Baseline" }
        $lines += $text.Count; $nonempty += @($text | Where-Object { ![string]::IsNullOrWhiteSpace($_) }).Count
    }
    [pscustomobject]@{ Files = $files.Count; PhysicalLines = $lines; NonBlankLines = $nonempty }
}
$filter = '^CloudLitePlayer/(?!.*(?:/bin/|/obj/|_wpftmp\.csproj$)).*\.(cs|xaml|csproj)$'
$oldFiles = @(git -C $root ls-tree -r --name-only $Baseline -- CloudLitePlayer | Where-Object { $_ -match $filter })
if ($LASTEXITCODE -ne 0 -or !$oldFiles.Count) { throw 'Run in the project checkout with the baseline Git commit available.' }
$newFiles = @(git -C $root ls-files --cached --others --exclude-standard -- CloudLitePlayer | Where-Object { $_ -match $filter -and (Test-Path (Join-Path $root $_)) })
[pscustomobject]@{ Baseline = $Baseline; Before = Counts $oldFiles $true; After = Counts $newFiles $false } | ConvertTo-Json
