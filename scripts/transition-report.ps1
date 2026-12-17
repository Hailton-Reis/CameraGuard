param(
    [string]$LogsDirectory = (Join-Path $env:LOCALAPPDATA 'CameraGuard\logs'),
    [string]$OutputDirectory = ""
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $LogsDirectory)) { throw "Pasta de logs não encontrada: $LogsDirectory" }
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $env:LOCALAPPDATA ("CameraGuard\validation\transitions-" + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$codes = @(
  'camera.recovery.started','camera.recovery.completed','camera.recovery.timeout',
  'recording.fast-restart','audio.source.changed','device.preferred-return.completed',
  'ffmpeg.stalled','ffmpeg.stall-recovery.completed','ffmpeg.unexpected-exit','epoch.started'
)
$rows = New-Object System.Collections.Generic.List[object]
Get-ChildItem $LogsDirectory -Filter 'cameraguard-*.jsonl' -File | Sort-Object Name | ForEach-Object {
    Get-Content $_.FullName | ForEach-Object {
        if (-not $_) { return }
        try { $e = $_ | ConvertFrom-Json } catch { return }
        if ($codes -notcontains [string]$e.code) { return }
        $elapsed = $null
        if ($e.data -and $null -ne $e.data.elapsedMs) { $elapsed = [double]$e.data.elapsedMs }
        $rows.Add([pscustomobject]@{
            atUtc = [string]$e.atUtc
            level = [string]$e.level
            code = [string]$e.code
            elapsedMs = $elapsed
            message = [string]$e.message
            data = if ($e.data) { $e.data | ConvertTo-Json -Compress -Depth 5 } else { '' }
        })
    }
}
$csv = Join-Path $OutputDirectory 'transition-events.csv'
$rows | Sort-Object atUtc | Export-Csv $csv -NoTypeInformation -Encoding UTF8
$timed = @($rows | Where-Object { $null -ne $_.elapsedMs })
$groups = @($timed | Group-Object code | ForEach-Object {
    $vals = @($_.Group | ForEach-Object { [double]$_.elapsedMs })
    [pscustomobject]@{
       code=$_.Name; count=$vals.Count;
       avgMs=[math]::Round((($vals | Measure-Object -Average).Average),1)
       minMs=[math]::Round((($vals | Measure-Object -Minimum).Minimum),1)
       maxMs=[math]::Round((($vals | Measure-Object -Maximum).Maximum),1)
    }
})
$summary = [ordered]@{ generatedAt=(Get-Date).ToString('o'); events=$rows.Count; timedEvents=$timed.Count; byCode=$groups }
$summary | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $OutputDirectory 'transition-summary.json') -Encoding UTF8
Write-Host "Relatório de transições salvo em: $OutputDirectory" -ForegroundColor Green
