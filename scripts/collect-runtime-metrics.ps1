param(
    [int]$DurationMinutes = 30,
    [int]$IntervalSeconds = 5,
    [string]$RecordingRoot = "",
    [string]$OutputDirectory = "",
    [string]$StopFile = "",
    [int]$StorageSampleEvery = 6
)
$ErrorActionPreference = "Stop"
if ($DurationMinutes -lt 1) { throw "DurationMinutes deve ser >= 1." }
if ($IntervalSeconds -lt 2) { throw "IntervalSeconds deve ser >= 2." }
if ($StorageSampleEvery -lt 1) { throw "StorageSampleEvery deve ser >= 1." }
if (-not $OutputDirectory) {
    $OutputDirectory = Join-Path $env:LOCALAPPDATA ("CameraGuard\validation\metrics-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
}
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$csvPath = Join-Path $OutputDirectory 'runtime-metrics.csv'
$summaryPath = Join-Path $OutputDirectory 'runtime-metrics-summary.json'

function Resolve-MediaScanRoot([string]$Root) {
    if (-not $Root -or -not (Test-Path $Root -PathType Container)) { return $null }
    try {
        $manifest = Get-ChildItem $Root -Recurse -Filter 'ASSISTIR_DIA*.m3u8' -File -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
        if ($manifest) { return $manifest.DirectoryName }
    } catch { }
    return $Root
}

function Get-RecordingBytesSince([string]$Root,[datetime]$SinceUtc) {
    if (-not $Root -or -not (Test-Path $Root -PathType Container)) { return $null }
    $sum = 0L
    try {
        Get-ChildItem $Root -Recurse -File -ErrorAction SilentlyContinue |
            Where-Object {
                $_.Extension -in '.m4s','.mp4' -and
                ($_.CreationTimeUtc -ge $SinceUtc -or $_.LastWriteTimeUtc -ge $SinceUtc)
            } |
            ForEach-Object { $sum += $_.Length }
        return $sum
    } catch { return $null }
}

function Get-DiskFreeGB([string]$Root) {
    if (-not $Root) { return $null }
    try {
        $full = [IO.Path]::GetFullPath($Root)
        $drive = New-Object IO.DriveInfo ([IO.Path]::GetPathRoot($full))
        return [math]::Round($drive.AvailableFreeSpace / 1GB, 3)
    } catch { return $null }
}
function Get-PowerSnapshot {
    try {
        Add-Type -AssemblyName System.Windows.Forms -ErrorAction SilentlyContinue
        $p = [System.Windows.Forms.SystemInformation]::PowerStatus
        $pct = if ($p.BatteryLifePercent -ge 0) { [int][math]::Round($p.BatteryLifePercent * 100) } else { $null }
        return @{ BatteryPercent=$pct; PowerLineStatus=$p.PowerLineStatus.ToString() }
    } catch { return @{ BatteryPercent=$null; PowerLineStatus='Unknown' } }
}
function Get-ChildFfmpegProcesses([int]$ParentPid) {
    try {
        $rows = @(Get-CimInstance Win32_Process -Filter "Name='ffmpeg.exe'" -ErrorAction Stop |
            Where-Object { [int]$_.ParentProcessId -eq $ParentPid })
        $procs = New-Object System.Collections.Generic.List[object]
        foreach ($row in $rows) {
            $p = Get-Process -Id ([int]$row.ProcessId) -ErrorAction SilentlyContinue
            if ($p) { $procs.Add($p) }
        }
        return @($procs)
    } catch { return @() }
}
function Get-GpuUtilizationByPid([int[]]$Pids) {
    if (-not $Pids -or $Pids.Count -eq 0) { return $null }
    try {
        $counter = Get-Counter '\GPU Engine(*)\Utilization Percentage' -ErrorAction Stop
        $sum = 0.0
        $matched = $false
        foreach ($sample in $counter.CounterSamples) {
            foreach ($pidValue in $Pids) {
                if ($sample.InstanceName -match "pid_$pidValue(?:_|$)") {
                    $sum += [double]$sample.CookedValue
                    $matched = $true
                    break
                }
            }
        }
        if (-not $matched) { return $null }
        return [math]::Round($sum,2)
    } catch { return $null }
}
function Get-AcpiTemperatureC {
    try {
        $temps = Get-CimInstance -Namespace root/wmi -ClassName MSAcpi_ThermalZoneTemperature -ErrorAction Stop |
            Where-Object { $_.CurrentTemperature -gt 0 } |
            ForEach-Object { ($_.CurrentTemperature / 10.0) - 273.15 }
        if (-not $temps) { return $null }
        return [math]::Round((($temps | Measure-Object -Average).Average),1)
    } catch { return $null }
}
function Sum-MemoryMB($Processes, [string]$Property) {
    $sum = 0L
    foreach ($p in @($Processes)) {
        try { $p.Refresh(); $sum += [long]$p.$Property } catch { }
    }
    return [math]::Round($sum / 1MB, 1)
}

$app = Get-Process CameraGuard -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $app) { throw "CameraGuard.exe não está em execução." }
$logical = [Environment]::ProcessorCount
$start = Get-Date
$startUtc = $start.ToUniversalTime()
$stopAt = $start.AddMinutes($DurationMinutes)
$lastAt = $start
$lastCpuSeconds = @{}
$rows = New-Object System.Collections.Generic.List[object]
$observedFfmpeg = $false
$mediaScanRoot = Resolve-MediaScanRoot $RecordingRoot
$lastRecordingBytes = if ($mediaScanRoot) { Get-RecordingBytesSince $mediaScanRoot $startUtc } else { $null }
$lastDiskFreeGB = Get-DiskFreeGB $RecordingRoot
$sampleIndex = 0
Write-Host "Coletando métricas por até $DurationMinutes min (CameraGuard PID $($app.Id))..." -ForegroundColor Cyan
if ($mediaScanRoot) { Write-Host "Medição de mídia limitada à pasta ativa: $mediaScanRoot" -ForegroundColor DarkGray }

while ((Get-Date) -lt $stopAt) {
    if ($StopFile -and (Test-Path $StopFile)) { break }
    Start-Sleep -Seconds $IntervalSeconds
    if ($StopFile -and (Test-Path $StopFile)) { break }
    $now = Get-Date
    try { $app.Refresh() } catch { break }
    if ($app.HasExited) { break }

    $ffmpegProcs = @(Get-ChildFfmpegProcesses $app.Id)
    if ($ffmpegProcs.Count -gt 0) { $observedFfmpeg = $true }
    $allProcs = @($app) + @($ffmpegProcs)
    $elapsed = [math]::Max(0.001, ($now - $lastAt).TotalSeconds)
    $appCpuDelta = 0.0
    $ffmpegCpuDelta = 0.0

    foreach ($p in $allProcs) {
        try {
            $p.Refresh()
            $current = [double]$p.TotalProcessorTime.TotalSeconds
            $key = [string]$p.Id
            if ($lastCpuSeconds.ContainsKey($key)) {
                $delta = [math]::Max(0.0, $current - [double]$lastCpuSeconds[$key])
                if ($p.Id -eq $app.Id) { $appCpuDelta += $delta } else { $ffmpegCpuDelta += $delta }
            }
            $lastCpuSeconds[$key] = $current
        } catch { }
    }

    $appCpuPct = [math]::Round(($appCpuDelta / $elapsed / $logical) * 100, 2)
    $ffmpegCpuPct = [math]::Round(($ffmpegCpuDelta / $elapsed / $logical) * 100, 2)
    $totalCpuPct = [math]::Round($appCpuPct + $ffmpegCpuPct, 2)
    $power = Get-PowerSnapshot
    $ffmpegPids = @($ffmpegProcs | ForEach-Object { $_.Id })
    $allPids = @($app.Id) + $ffmpegPids

    if (($sampleIndex % $StorageSampleEvery) -eq 0) {
        if ($mediaScanRoot) { $lastRecordingBytes = Get-RecordingBytesSince $mediaScanRoot $startUtc }
        $lastDiskFreeGB = Get-DiskFreeGB $RecordingRoot
    }

    $row = [pscustomobject]@{
        timestamp = $now.ToString('o')
        cameraGuardPid = $app.Id
        ffmpegPids = ($ffmpegPids -join ';')
        ffmpegProcessCount = $ffmpegProcs.Count
        recordingPipelineObserved = $observedFfmpeg
        appCpuPercent = $appCpuPct
        ffmpegCpuPercent = $ffmpegCpuPct
        totalCpuPercent = $totalCpuPct
        appWorkingSetMB = [math]::Round($app.WorkingSet64 / 1MB, 1)
        ffmpegWorkingSetMB = Sum-MemoryMB $ffmpegProcs 'WorkingSet64'
        totalWorkingSetMB = [math]::Round(($app.WorkingSet64 / 1MB) + (Sum-MemoryMB $ffmpegProcs 'WorkingSet64'), 1)
        appPrivateMemoryMB = [math]::Round($app.PrivateMemorySize64 / 1MB, 1)
        ffmpegPrivateMemoryMB = Sum-MemoryMB $ffmpegProcs 'PrivateMemorySize64'
        totalPrivateMemoryMB = [math]::Round(($app.PrivateMemorySize64 / 1MB) + (Sum-MemoryMB $ffmpegProcs 'PrivateMemorySize64'), 1)
        gpuEnginePercent = Get-GpuUtilizationByPid $allPids
        ffmpegGpuEnginePercent = Get-GpuUtilizationByPid $ffmpegPids
        acpiThermalZoneC = Get-AcpiTemperatureC
        batteryPercent = $power.BatteryPercent
        powerLineStatus = $power.PowerLineStatus
        diskFreeGB = $lastDiskFreeGB
        recordingBytesSinceStart = $lastRecordingBytes
    }
    $rows.Add($row)
    $lastAt = $now
    $sampleIndex++
}

$rows | Export-Csv $csvPath -NoTypeInformation -Encoding UTF8

function Get-MemorySlopeMBPerHour($Samples) {
    $usable = @($Samples | Where-Object {
        try { ([datetime]$_.timestamp) -ge $start.AddMinutes(2) } catch { $false }
    })
    if ($usable.Count -lt 3) { return $null }
    $t0 = [datetime]$usable[0].timestamp
    $xs = New-Object System.Collections.Generic.List[double]
    $ys = New-Object System.Collections.Generic.List[double]
    foreach ($sample in $usable) {
        $xs.Add((([datetime]$sample.timestamp) - $t0).TotalHours)
        $ys.Add([double]$sample.totalPrivateMemoryMB)
    }
    $xAvg = ($xs | Measure-Object -Average).Average
    $yAvg = ($ys | Measure-Object -Average).Average
    $num = 0.0; $den = 0.0
    for ($i=0; $i -lt $xs.Count; $i++) {
        $dx = $xs[$i] - $xAvg
        $num += $dx * ($ys[$i] - $yAvg)
        $den += $dx * $dx
    }
    if ($den -le 0) { return $null }
    return [math]::Round($num / $den, 2)
}

$finalBytes = if ($mediaScanRoot) { Get-RecordingBytesSince $mediaScanRoot $startUtc } else { $null }
$elapsedHours = [math]::Max(0.0001, ((Get-Date) - $start).TotalHours)
$summary = [ordered]@{
    schemaVersion = 4
    patch = 'R016.13'
    generatedAt = (Get-Date).ToString('o')
    samples = $rows.Count
    elapsedMinutes = [math]::Round(((Get-Date)-$start).TotalMinutes,2)
    recordingPipelineObserved = $observedFfmpeg
    mediaScanRootResolved = -not [string]::IsNullOrWhiteSpace($mediaScanRoot)
    storageSampleEvery = $StorageSampleEvery
    avgAppCpuPercent = if ($rows.Count) { [math]::Round((($rows | Measure-Object appCpuPercent -Average).Average),2) } else { $null }
    avgFfmpegCpuPercent = if ($rows.Count) { [math]::Round((($rows | Measure-Object ffmpegCpuPercent -Average).Average),2) } else { $null }
    avgTotalCpuPercent = if ($rows.Count) { [math]::Round((($rows | Measure-Object totalCpuPercent -Average).Average),2) } else { $null }
    maxTotalCpuPercent = if ($rows.Count) { [math]::Round((($rows | Measure-Object totalCpuPercent -Maximum).Maximum),2) } else { $null }
    avgAppWorkingSetMB = if ($rows.Count) { [math]::Round((($rows | Measure-Object appWorkingSetMB -Average).Average),1) } else { $null }
    avgFfmpegWorkingSetMB = if ($rows.Count) { [math]::Round((($rows | Measure-Object ffmpegWorkingSetMB -Average).Average),1) } else { $null }
    avgTotalWorkingSetMB = if ($rows.Count) { [math]::Round((($rows | Measure-Object totalWorkingSetMB -Average).Average),1) } else { $null }
    maxTotalWorkingSetMB = if ($rows.Count) { [math]::Round((($rows | Measure-Object totalWorkingSetMB -Maximum).Maximum),1) } else { $null }
    avgTotalPrivateMemoryMB = if ($rows.Count) { [math]::Round((($rows | Measure-Object totalPrivateMemoryMB -Average).Average),1) } else { $null }
    maxTotalPrivateMemoryMB = if ($rows.Count) { [math]::Round((($rows | Measure-Object totalPrivateMemoryMB -Maximum).Maximum),1) } else { $null }
    privateMemorySlopeMBPerHour = Get-MemorySlopeMBPerHour $rows
    avgGpuEnginePercent = if (@($rows | Where-Object { $null -ne $_.gpuEnginePercent }).Count) { [math]::Round((($rows | Where-Object { $null -ne $_.gpuEnginePercent } | Measure-Object gpuEnginePercent -Average).Average),2) } else { $null }
    avgFfmpegGpuEnginePercent = if (@($rows | Where-Object { $null -ne $_.ffmpegGpuEnginePercent }).Count) { [math]::Round((($rows | Where-Object { $null -ne $_.ffmpegGpuEnginePercent } | Measure-Object ffmpegGpuEnginePercent -Average).Average),2) } else { $null }
    generatedMediaBytes = $finalBytes
    estimatedGrowthGBPerHour = if ($null -ne $finalBytes) { [math]::Round(($finalBytes/1GB)/$elapsedHours,3) } else { $null }
    stopReason = if ($StopFile -and (Test-Path $StopFile)) { 'stop-file' } elseif ((Get-Date) -ge $stopAt) { 'duration' } else { 'app-exited' }
    note = 'CPU/RAM distinguem CameraGuard e FFmpeg. Working set e memória privada total são registrados; a inclinação de memória privada ignora os 2 primeiros minutos para reduzir o efeito de warm-up. O cálculo de GB/h considera mídia criada/modificada desde o início dentro da pasta do dia ativa. GPU Engine depende dos contadores do Windows; ACPI não equivale automaticamente à temperatura real da CPU/GPU.'
}
$summary | ConvertTo-Json -Depth 6 | Set-Content $summaryPath -Encoding UTF8
Write-Host "Métricas salvas em: $OutputDirectory" -ForegroundColor Green
