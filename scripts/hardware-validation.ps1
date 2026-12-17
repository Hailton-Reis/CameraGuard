param(
    [string]$PublishDir = (Join-Path $PSScriptRoot '..\publish'),
    [string]$RecordingRoot = '',
    [int]$MetricsMinutes = 30,
    [switch]$SkipMetrics
)
$ErrorActionPreference = 'Stop'

function Invoke-NativeCapture {
    param(
        [Parameter(Mandatory=$true)][string]$FilePath,
        [Parameter(Mandatory=$true)][string]$Arguments,
        [Parameter(Mandatory=$true)][string]$OutputPath,
        [int[]]$AllowedExitCodes = @(0),
        [int]$TimeoutSeconds = 20
    )

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $psi
    try {
        if (-not $process.Start()) { throw "Não foi possível iniciar $FilePath" }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()

        if (-not $process.WaitForExit([Math]::Max(1,$TimeoutSeconds) * 1000)) {
            try { $process.Kill() } catch {}
            try { $process.WaitForExit(2000) | Out-Null } catch {}
            throw "Timeout de $TimeoutSeconds s no comando nativo: $FilePath $Arguments"
        }

        $stdout = $stdoutTask.GetAwaiter().GetResult()
        $stderr = $stderrTask.GetAwaiter().GetResult()
        @($stdout, $stderr) | Where-Object { $_ } | Set-Content $OutputPath -Encoding UTF8
        if ($AllowedExitCodes -notcontains $process.ExitCode) {
            throw "Comando nativo falhou (exit $($process.ExitCode)): $FilePath $Arguments"
        }
        return [pscustomobject]@{ ExitCode=$process.ExitCode; StdOut=$stdout; StdErr=$stderr }
    }
    finally {
        $process.Dispose()
    }
}

function Read-ConfigSafe {
    $configPath = Join-Path $env:LOCALAPPDATA 'CameraGuard\config.json'
    if (-not (Test-Path $configPath -PathType Leaf)) { return $null }
    try { return Get-Content $configPath -Raw -Encoding UTF8 | ConvertFrom-Json }
    catch { return $null }
}

function Resolve-RecordingRoot([string]$ExplicitRoot, $Config) {
    if (-not [string]::IsNullOrWhiteSpace($ExplicitRoot)) { return $ExplicitRoot }
    try {
        $candidate = [string]$Config.storage.rootDirectory
        if (-not [string]::IsNullOrWhiteSpace($candidate)) { return $candidate }
    } catch { }
    return ''
}

function Add-Marker([System.Collections.Generic.List[object]]$List,[string]$Name) {
    $List.Add([pscustomobject]@{
        marker=$Name
        local=(Get-Date).ToString('o')
        utc=[DateTimeOffset]::UtcNow.ToString('o')
    })
}

function Confirm-And-Mark([System.Collections.Generic.List[object]]$List,[string]$Name,[string]$Instruction) {
    Read-Host "$Instruction`nPressione ENTER quando o estado estiver confirmado"
    Add-Marker $List $Name
}

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$out = Join-Path $env:LOCALAPPDATA "CameraGuard\validation\hardware-$stamp"
New-Item -ItemType Directory -Force -Path $out | Out-Null
$ffmpeg = Join-Path $PublishDir 'ffmpeg\ffmpeg.exe'
$app = Join-Path $PublishDir 'CameraGuard.exe'
if (!(Test-Path $app)) { throw "CameraGuard.exe ausente em $PublishDir" }
if (!(Test-Path $ffmpeg)) { throw "ffmpeg.exe ausente em $PublishDir\ffmpeg" }

$config = Read-ConfigSafe
$RecordingRoot = Resolve-RecordingRoot $RecordingRoot $config

$testContext = [ordered]@{
    schemaVersion = 1
    project = 'CameraGuard'
    patch = 'R016.13'
    version = '0.16.0'
    generatedAt = (Get-Date).ToString('o')
    metricsMinutes = $MetricsMinutes
    recordingRootResolved = -not [string]::IsNullOrWhiteSpace($RecordingRoot)
    configVersion = $(if ($config) { $config.configVersion } else { $null })
    recording = [ordered]@{
        width = $(if ($config) { $config.recording.width } else { $null })
        height = $(if ($config) { $config.recording.height } else { $null })
        fpsCeiling = $(if ($config) { $config.recording.fps } else { $null })
        fragmentSeconds = $(if ($config) { $config.recording.fragmentSeconds } else { $null })
        adaptiveRecordingEnabled = $(if ($config) { $config.recording.adaptiveRecordingEnabled } else { $null })
        adaptiveMinFps = $(if ($config) { $config.recording.adaptiveMinFps } else { $null })
        adaptiveMotionProfile = $(if ($config) { $config.recording.adaptiveMotionProfile } else { $null })
        adaptiveKeyframeSeconds = $(if ($config) { $config.recording.adaptiveKeyframeSeconds } else { $null })
        lowMemoryMode = $(if ($config) { $config.recording.lowMemoryMode } else { $null })
        qualityPreset = $(if ($config) { $config.recording.qualityPreset } else { $null })
        videoBitrateKbps = $(if ($config) { $config.recording.videoBitrateKbps } else { $null })
        videoMaxBitrateKbps = $(if ($config) { $config.recording.videoMaxBitrateKbps } else { $null })
        preferredCodec = $(if ($config) { $config.recording.preferredCodec } else { $null })
    }
}
$testContext | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $out 'adaptive-test-context.json') -Encoding UTF8

Write-Host '1/5 — Verificando release e smoke test...' -ForegroundColor Cyan
& (Join-Path $PSScriptRoot 'verify-release.ps1') -PublishDir $PublishDir -Version '0.16.0'
& (Join-Path $PSScriptRoot 'synthetic-smoke-test.ps1') -PublishDir $PublishDir -DurationSeconds 60 -FragmentSeconds 10

Write-Host '2/5 — Inventário do Windows/hardware...' -ForegroundColor Cyan
$computer = Get-CimInstance Win32_ComputerSystem
$os = Get-CimInstance Win32_OperatingSystem
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1
$gpus = @(Get-CimInstance Win32_VideoController | Select-Object Name,DriverVersion,AdapterRAM)
[ordered]@{
 generatedAt=(Get-Date).ToString('o'); computerModel=$computer.Model; manufacturer=$computer.Manufacturer;
 os=$os.Caption; osVersion=$os.Version; cpu=$cpu.Name; logicalProcessors=$cpu.NumberOfLogicalProcessors;
 memoryGB=[math]::Round($computer.TotalPhysicalMemory/1GB,2); gpu=$gpus
} | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $out 'hardware.json') -Encoding UTF8
Invoke-NativeCapture -FilePath $ffmpeg -Arguments '-hide_banner -version' -OutputPath (Join-Path $out 'ffmpeg-version.txt') | Out-Null
# O FFmpeg retorna exit 1 ao listar DirectShow com "-i dummy"; isso é esperado.
Invoke-NativeCapture -FilePath $ffmpeg -Arguments '-hide_banner -list_devices true -f dshow -i dummy' -OutputPath (Join-Path $out 'directshow-devices.txt') -AllowedExitCodes @(0,1) | Out-Null
Invoke-NativeCapture -FilePath $ffmpeg -Arguments '-hide_banner -encoders' -OutputPath (Join-Path $out 'ffmpeg-encoders.txt') | Out-Null

Write-Host '3/5 — Abrindo CameraGuard e iniciando ensaio adaptativo...' -ForegroundColor Cyan
if (-not (Get-Process CameraGuard -ErrorAction SilentlyContinue)) { Start-Process $app }
Write-Host 'Conclua o assistente inicial/Testar sistema se aparecer. Depois siga os marcadores.' -ForegroundColor Yellow
if (-not $RecordingRoot) {
    Write-Warning 'Pasta de gravação não foi detectada no config.json. CPU/RAM serão medidos, mas GB/h ficará indisponível salvo se -RecordingRoot for informado.'
}
$markers = New-Object System.Collections.Generic.List[object]
Confirm-And-Mark $markers 'recording-primary' 'Inicie a gravação e confirme que a webcam externa/principal está ativa.'

$metricsProc = $null
$metricsStopFile = Join-Path $out 'metrics.stop'
if (Test-Path $metricsStopFile) { Remove-Item $metricsStopFile -Force }
if (-not $SkipMetrics) {
    $metricsScript = Join-Path $PSScriptRoot 'collect-runtime-metrics.ps1'
    $args = @('-NoProfile','-ExecutionPolicy','Bypass','-File',$metricsScript,'-DurationMinutes',$MetricsMinutes,'-OutputDirectory',(Join-Path $out 'metrics'),'-StopFile',$metricsStopFile)
    if ($RecordingRoot) { $args += @('-RecordingRoot',$RecordingRoot) }
    $metricsProc = Start-Process powershell -ArgumentList $args -PassThru -WindowStyle Minimized
}

Add-Marker $markers 'static-scene-start'
Read-Host 'Deixe a cena o mais parada possível por cerca de 10 minutos. Pressione ENTER ao final dessa fase'
Add-Marker $markers 'static-scene-end'
Add-Marker $markers 'movement-phase-start'
Read-Host 'Faça movimentos normais diante da câmera por cerca de 5 minutos. Pressione ENTER ao final dessa fase'
Add-Marker $markers 'movement-phase-end'

Confirm-And-Mark $markers 'camera-unplugged' 'Desconecte a webcam externa/principal.'
Confirm-And-Mark $markers 'camera-fallback-visible' 'Espere o CameraGuard indicar câmera reserva e confirme que a gravação continuou.'
Confirm-And-Mark $markers 'camera-reconnected' 'Reconecte a webcam externa/principal.'
Confirm-And-Mark $markers 'camera-primary-returned' 'Espere o retorno automático para a câmera principal.'
Confirm-And-Mark $markers 'microphone-unplugged' 'Desconecte o microfone principal (ou a webcam se ele estiver nela), sem remover a câmera do teste atual.'
Confirm-And-Mark $markers 'audio-fallback-or-video-only' 'Confirme fallback de áudio ou gravação de vídeo sem áudio.'
Confirm-And-Mark $markers 'microphone-returned' 'Reconecte o microfone e aguarde o retorno.'
Confirm-And-Mark $markers 'display-lock-tested' 'Bloqueie a tela/aguarde o display apagar por alguns minutos; depois retorne e confirme que a gravação segue ativa.'
Confirm-And-Mark $markers 'recording-stopped' 'Pare a gravação normalmente.'
if ($metricsProc) { New-Item -ItemType File -Force -Path $metricsStopFile | Out-Null }
$markers | Export-Csv (Join-Path $out 'markers.csv') -NoTypeInformation -Encoding UTF8

Write-Host '4/5 — Consolidando telemetria...' -ForegroundColor Cyan
& (Join-Path $PSScriptRoot 'transition-report.ps1') -OutputDirectory (Join-Path $out 'transitions')
if ($metricsProc) {
    try {
        if (-not $metricsProc.WaitForExit(20000)) { Write-Warning 'Coletor de métricas ainda não encerrou após 20 s.' }
    } catch { Write-Warning $_.Exception.Message }
}

$metricsSummaryPath = Join-Path $out 'metrics\runtime-metrics-summary.json'
$metricsSummary = $null
if (Test-Path $metricsSummaryPath -PathType Leaf) {
    try { $metricsSummary = Get-Content $metricsSummaryPath -Raw -Encoding UTF8 | ConvertFrom-Json } catch { }
}
[ordered]@{
    schemaVersion = 1
    patch = 'R016.13'
    generatedAt = (Get-Date).ToString('o')
    markerCount = $markers.Count
    recordingRootResolved = -not [string]::IsNullOrWhiteSpace($RecordingRoot)
    adaptiveEnabled = $(if ($config) { $config.recording.adaptiveRecordingEnabled } else { $null })
    lowMemoryMode = $(if ($config) { $config.recording.lowMemoryMode } else { $null })
    metrics = $metricsSummary
} | ConvertTo-Json -Depth 8 | Set-Content (Join-Path $out 'adaptive-validation-summary.json') -Encoding UTF8

Write-Host '5/5 — Validando timeline mais recente...' -ForegroundColor Cyan
if ($RecordingRoot -and (Test-Path $RecordingRoot)) {
    $manifest = Get-ChildItem $RecordingRoot -Recurse -Filter 'ASSISTIR_DIA*.m3u8' -File | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($manifest) {
        & (Join-Path $PSScriptRoot 'validate-day.ps1') -Manifest $manifest.FullName -FfmpegExe $ffmpeg -OutputDirectory (Join-Path $out 'day-validation')
    }
}
Write-Host "Validação física registrada em: $out" -ForegroundColor Green
Write-Host 'Depois execute 03_RESUMIR_TESTE_INTEGRADO.cmd para consolidar Gate + runtime + métricas R016.13.' -ForegroundColor Cyan
Write-Host 'Envie apenas o pacote de suporte do próprio CameraGuard se precisar de diagnóstico; as gravações não são incluídas.' -ForegroundColor Cyan
