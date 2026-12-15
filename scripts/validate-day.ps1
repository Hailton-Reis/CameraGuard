param(
    [Parameter(Mandatory=$true)][string]$Manifest,
    [string]$FfmpegExe = "",
    [string]$OutputDirectory = ""
)
$ErrorActionPreference = "Stop"
$Manifest = (Resolve-Path $Manifest).Path
$base = Split-Path -Parent $Manifest
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $base '_validation' }
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
if (-not $FfmpegExe) {
    $candidate = Join-Path $PSScriptRoot '..\publish\ffmpeg\ffmpeg.exe'
    if (Test-Path $candidate) { $FfmpegExe = $candidate }
}
if (-not $FfmpegExe -or -not (Test-Path $FfmpegExe)) { throw 'Informe -FfmpegExe ou gere o publish com ffmpeg.exe.' }

$lines = Get-Content $Manifest
$durations = @()
$missing = New-Object System.Collections.Generic.List[string]
$segments = New-Object System.Collections.Generic.List[string]
$maps = New-Object System.Collections.Generic.List[string]
foreach ($line in $lines) {
    if ($line -match '^#EXTINF:([0-9.]+)') { $durations += [double]::Parse($matches[1],[Globalization.CultureInfo]::InvariantCulture) }
    elseif ($line -match '^#EXT-X-MAP:URI="([^"]+)"') { $maps.Add($matches[1]) }
    elseif ($line -and -not $line.StartsWith('#')) { $segments.Add($line.Trim()) }
}
foreach ($ref in @($maps) + @($segments)) {
    $path = Join-Path $base ($ref -replace '/','\')
    if (-not (Test-Path $path -PathType Leaf)) { $missing.Add($ref) }
}
$decodeLog = Join-Path $OutputDirectory 'decode.log'
& $FfmpegExe -hide_banner -v error -i $Manifest -map 0:v:0? -map 0:a:0? -f null - 2> $decodeLog
$decodeExit = $LASTEXITCODE
$duration = ($durations | Measure-Object -Sum).Sum
$result = [ordered]@{
    generatedAt = (Get-Date).ToString('o')
    manifest = $Manifest
    durationSecondsFromExtInf = [math]::Round([double]$duration,3)
    fragments = $segments.Count
    initMaps = $maps.Count
    discontinuities = ($lines | Where-Object { $_ -eq '#EXT-X-DISCONTINUITY' }).Count
    missingReferences = @($missing)
    decodeExitCode = $decodeExit
    status = if ($missing.Count -eq 0 -and $decodeExit -eq 0) { 'PASS' } else { 'FAIL' }
}
$result | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $OutputDirectory 'day-validation.json') -Encoding UTF8
if ($result.status -ne 'PASS') { throw "Validação falhou. Ausentes=$($missing.Count), decodeExit=$decodeExit" }
Write-Host "Timeline diária: PASS — $($segments.Count) fragments / $([math]::Round($duration,1)) s" -ForegroundColor Green
