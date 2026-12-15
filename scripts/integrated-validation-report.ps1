param(
    [string]$ProjectRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$AppDataRoot = (Join-Path $env:LOCALAPPDATA 'CameraGuard'),
    [switch]$RequireRuntimeEvidence
)
$ErrorActionPreference = 'Stop'

$ArtifactsDir = Join-Path $ProjectRoot 'artifacts\integrated-validation'
New-Item -ItemType Directory -Force -Path $ArtifactsDir | Out-Null
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$jsonPath = Join-Path $ArtifactsDir "integrated-validation-$stamp.json"
$mdPath = Join-Path $ArtifactsDir "integrated-validation-$stamp.md"
$latestJson = Join-Path $ArtifactsDir 'latest-integrated-validation.json'
$latestMd = Join-Path $ArtifactsDir 'latest-integrated-validation.md'

function Read-JsonSafe([string]$Path) {
    if (-not (Test-Path $Path -PathType Leaf)) { return $null }
    try { return Get-Content $Path -Raw -Encoding UTF8 | ConvertFrom-Json }
    catch { return [pscustomobject]@{ __parseError = $_.Exception.Message } }
}
function New-Check([string]$Name,[string]$Status,[string]$Detail,[string]$Evidence='') {
    [pscustomobject]@{ name=$Name; status=$Status; detail=$Detail; evidence=$Evidence }
}
function Latest-File([string]$Directory,[string]$Pattern) {
    if (-not (Test-Path $Directory -PathType Container)) { return $null }
    Get-ChildItem $Directory -File -Filter $Pattern -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
}
function Latest-Directory([string]$Directory,[string]$Pattern) {
    if (-not (Test-Path $Directory -PathType Container)) { return $null }
    Get-ChildItem $Directory -Directory -Filter $Pattern -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
}

$checks = New-Object System.Collections.Generic.List[object]
$buildPath = Join-Path $ProjectRoot 'artifacts\build-logs\latest-build.json'
$build = Read-JsonSafe $buildPath
$buildFinishedUtc = $null
if ($null -eq $build) {
    $checks.Add((New-Check 'windows-build' 'PENDING' 'latest-build.json ainda não existe.' $buildPath))
} elseif ($build.__parseError) {
    $checks.Add((New-Check 'windows-build' 'FAIL' "latest-build.json inválido: $($build.__parseError)" $buildPath))
} else {
    if ($build.finishedAt) { try { $buildFinishedUtc = ([DateTimeOffset]::Parse([string]$build.finishedAt)).UtcDateTime } catch { } }
    $status = if ([string]$build.status -eq 'PASS') { 'PASS' } else { 'FAIL' }
    $checks.Add((New-Check 'windows-build' $status "Gate=$($build.status); failedStage=$($build.failedStage); failedModule=$($build.failedModule)" $buildPath))
}

$diag = Join-Path $AppDataRoot 'diagnostics'
$logs = Join-Path $AppDataRoot 'logs'
$moduleHealthPath = Join-Path $diag 'module-health-latest.json'
$module = Read-JsonSafe $moduleHealthPath
if ($null -eq $module) {
    $checks.Add((New-Check 'module-health' 'PENDING' 'Relatório de saúde ainda não existe; abra o app após o build.' $moduleHealthPath))
} elseif ($module.__parseError) {
    $checks.Add((New-Check 'module-health' 'FAIL' "module-health inválido: $($module.__parseError)" $moduleHealthPath))
} else {
    $overall = [string]$module.overallStatus
    if ([string]::IsNullOrWhiteSpace($overall) -and $module.checks) {
        $fails = @($module.checks | Where-Object { [string]$_.status -eq 'Fail' }).Count
        $warns = @($module.checks | Where-Object { [string]$_.status -eq 'Warning' }).Count
        $overall = if ($fails -gt 0) { 'FAIL' } elseif ($warns -gt 0) { 'WARNING' } else { 'PASS' }
    }
    $status = switch ($overall.ToUpperInvariant()) { 'FAIL' {'FAIL'} 'WARNING' {'WARNING'} default {'PASS'} }
    $checks.Add((New-Check 'module-health' $status "Estado=$overall" $moduleHealthPath))
}

$preflight = Latest-File $diag 'preflight*.txt'
if ($null -eq $preflight) {
    $checks.Add((New-Check 'preflight' 'PENDING' 'Nenhum preflight TXT localizado; use Testar sistema uma vez no teste integrado.' $diag))
} else {
    $checks.Add((New-Check 'preflight' 'INFO' "Último relatório: $($preflight.Name)" $preflight.FullName))
}

$runtimeFaults = Join-Path $logs 'runtime-faults.jsonl'
if (Test-Path $runtimeFaults -PathType Leaf) {
    $faults = New-Object System.Collections.Generic.List[object]
    $parseErrors = 0
    foreach ($line in @(Get-Content $runtimeFaults -ErrorAction SilentlyContinue)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        try {
            $entry = $line | ConvertFrom-Json
            if ([string]$entry.source -eq 'runtime.monitor.started') { continue }
            if ($buildFinishedUtc -and $entry.atUtc) {
                try {
                    $entryUtc = ([DateTimeOffset]::Parse([string]$entry.atUtc)).UtcDateTime
                    if ($entryUtc -lt $buildFinishedUtc) { continue }
                } catch { }
            }
            $faults.Add($entry)
        } catch { $parseErrors++ }
    }
    if ($faults.Count -gt 0) {
        $checks.Add((New-Check 'runtime-faults' 'WARNING' "$($faults.Count) falha(s) global(is) real(is) registrada(s) na rodada; eventos runtime.monitor.started são ignorados." $runtimeFaults))
    } elseif ($parseErrors -gt 0) {
        $checks.Add((New-Check 'runtime-faults' 'WARNING' "Nenhuma falha interpretável, mas $parseErrors linha(s) do runtime-faults.jsonl não puderam ser analisadas." $runtimeFaults))
    } else {
        $checks.Add((New-Check 'runtime-faults' 'PASS' 'Nenhuma exceção global relevante registrada na rodada; evento de inicialização do monitor não conta como falha.' $runtimeFaults))
    }
} else {
    $checks.Add((New-Check 'runtime-faults' 'PASS' 'Nenhuma falha global registrada.' $runtimeFaults))
}

$appLog = Latest-File $logs 'cameraguard-*.jsonl'
if ($appLog) {
    $errorLines = @(Select-String -Path $appLog.FullName -SimpleMatch '"level":"error"' -ErrorAction SilentlyContinue).Count
    $status = if ($errorLines -gt 0) { 'WARNING' } else { 'PASS' }
    $checks.Add((New-Check 'app-log' $status "$errorLines linha(s) de erro no log diário mais recente; o relatório não presume que erros antigos pertençam ao ensaio atual." $appLog.FullName))
} else {
    $checks.Add((New-Check 'app-log' 'PENDING' 'Log de runtime ainda não existe.' $logs))
}

$playerLog = Join-Path $logs 'player.log'
if (Test-Path $playerLog -PathType Leaf) {
    $failed = @(Select-String -Path $playerLog -Pattern 'player\.media\.failed|player\..*failed' -ErrorAction SilentlyContinue).Count
    $status = if ($failed -gt 0) { 'WARNING' } else { 'PASS' }
    $checks.Add((New-Check 'playback-log' $status "$failed evento(s) de falha localizados no player.log; confirmar visualmente fluidez/seek." $playerLog))
} else {
    $checks.Add((New-Check 'playback-log' 'PENDING' 'player.log ainda não existe; abrir uma gravação no teste integrado.' $playerLog))
}

foreach ($entry in @(
    @{Name='catalog-migration'; Path=(Join-Path $diag 'catalog-migration-latest.json')},
    @{Name='storage-root-migration'; Path=(Join-Path $diag 'storage-root-migration-latest.json')},
    @{Name='update-channel'; Path=(Join-Path $diag 'update-channel-latest.json')}
)) {
    if (Test-Path $entry.Path -PathType Leaf) {
        $checks.Add((New-Check $entry.Name 'INFO' 'Relatório disponível para correlação.' $entry.Path))
    } else {
        $checks.Add((New-Check $entry.Name 'INFO' 'Sem relatório nesta execução; pode ser normal se o módulo não foi acionado.' $entry.Path))
    }
}

$codeSign = Join-Path $ProjectRoot 'publish\codesign-report.json'
$sign = Read-JsonSafe $codeSign
if ($null -eq $sign) {
    $checks.Add((New-Check 'code-signing' 'PENDING' 'Relatório de assinatura ainda não existe.' $codeSign))
} elseif ($sign.__parseError) {
    $checks.Add((New-Check 'code-signing' 'FAIL' "codesign-report inválido: $($sign.__parseError)" $codeSign))
} else {
    $signStatus = [string]$sign.status
    $mapped = if ($signStatus -eq 'SIGNED') { 'PASS' } elseif ($signStatus -eq 'SKIPPED') { 'WARNING' } else { 'FAIL' }
    $checks.Add((New-Check 'code-signing' $mapped "Estado=$signStatus. SKIPPED é aceito apenas para build interno." $codeSign))
}

$installerPolicy = Join-Path $ProjectRoot 'installer-output\installer-policy.json'
$installerRelease = Join-Path $ProjectRoot 'installer-output\installer-release.json'
if ((Test-Path $installerPolicy -PathType Leaf) -and (Test-Path $installerRelease -PathType Leaf)) {
    $checks.Add((New-Check 'installer' 'INFO' 'Relatórios do instalador disponíveis; upgrade/uninstall ainda exigem execução real.' $installerPolicy))
} else {
    $checks.Add((New-Check 'installer' 'PENDING' 'Gere o instalador depois do Gate para produzir política/hash/assinatura.' (Split-Path $installerPolicy -Parent)))
}

# R016.13: correlaciona o ensaio físico adaptativo e as métricas de CPU/RAM/GB-h.
$validationRoot = Join-Path $AppDataRoot 'validation'
$latestHardware = Latest-Directory $validationRoot 'hardware-*'
$performance = $null
if ($null -eq $latestHardware) {
    $checks.Add((New-Check 'adaptive-runtime-metrics' 'PENDING' 'Nenhum ensaio hardware-* R016.13 localizado; execute 01_TESTAR_HARDWARE.cmd após o Gate.' $validationRoot))
} else {
    $contextPath = Join-Path $latestHardware.FullName 'adaptive-test-context.json'
    $summaryPath = Join-Path $latestHardware.FullName 'adaptive-validation-summary.json'
    $metricsPath = Join-Path $latestHardware.FullName 'metrics\runtime-metrics-summary.json'
    $markersPath = Join-Path $latestHardware.FullName 'markers.csv'
    $context = Read-JsonSafe $contextPath
    $adaptiveSummary = Read-JsonSafe $summaryPath
    $metrics = Read-JsonSafe $metricsPath

    if ($null -eq $metrics) {
        $checks.Add((New-Check 'adaptive-runtime-metrics' 'PENDING' 'Ensaio localizado, mas runtime-metrics-summary.json ainda não existe.' $metricsPath))
    } elseif ($metrics.__parseError) {
        $checks.Add((New-Check 'adaptive-runtime-metrics' 'FAIL' "runtime-metrics-summary.json inválido: $($metrics.__parseError)" $metricsPath))
    } else {
        $elapsed = 0.0
        try { $elapsed = [double]$metrics.elapsedMinutes } catch { }
        $pipeline = [bool]$metrics.recordingPipelineObserved
        $metricStatus = if (-not $pipeline) { 'FAIL' } elseif ($elapsed -lt 10) { 'WARNING' } else { 'PASS' }
        $detail = "pipeline=$pipeline; duração=$elapsed min; CPU média=$($metrics.avgTotalCpuPercent)%; RAM WS média/máx=$($metrics.avgTotalWorkingSetMB)/$($metrics.maxTotalWorkingSetMB) MB; RAM privada máx=$($metrics.maxTotalPrivateMemoryMB) MB; inclinação privada=$($metrics.privateMemorySlopeMBPerHour) MB/h; estimativa=$($metrics.estimatedGrowthGBPerHour) GB/h"
        $checks.Add((New-Check 'adaptive-runtime-metrics' $metricStatus $detail $metricsPath))
        $performance = [ordered]@{
            hardwareDirectory = $latestHardware.FullName
            elapsedMinutes = $metrics.elapsedMinutes
            recordingPipelineObserved = $metrics.recordingPipelineObserved
            avgTotalCpuPercent = $metrics.avgTotalCpuPercent
            maxTotalCpuPercent = $metrics.maxTotalCpuPercent
            avgTotalWorkingSetMB = $metrics.avgTotalWorkingSetMB
            maxTotalWorkingSetMB = $metrics.maxTotalWorkingSetMB
            avgTotalPrivateMemoryMB = $metrics.avgTotalPrivateMemoryMB
            maxTotalPrivateMemoryMB = $metrics.maxTotalPrivateMemoryMB
            privateMemorySlopeMBPerHour = $metrics.privateMemorySlopeMBPerHour
            avgGpuEnginePercent = $metrics.avgGpuEnginePercent
            estimatedGrowthGBPerHour = $metrics.estimatedGrowthGBPerHour
            adaptiveRecordingEnabled = $(if ($context) { $context.recording.adaptiveRecordingEnabled } else { $null })
            lowMemoryMode = $(if ($context) { $context.recording.lowMemoryMode } else { $null })
            motionProfile = $(if ($context) { $context.recording.adaptiveMotionProfile } else { $null })
        }
    }

    if (Test-Path $markersPath -PathType Leaf) {
        $markerCount = @(Import-Csv $markersPath -ErrorAction SilentlyContinue).Count
        $markerStatus = if ($markerCount -ge 10) { 'PASS' } else { 'WARNING' }
        $checks.Add((New-Check 'physical-markers' $markerStatus "$markerCount marcador(es) registrados no ensaio físico." $markersPath))
    } else {
        $checks.Add((New-Check 'physical-markers' 'PENDING' 'markers.csv ainda não existe; o ensaio físico não foi concluído.' $markersPath))
    }

    if ($adaptiveSummary -and -not $adaptiveSummary.__parseError) {
        $checks.Add((New-Check 'adaptive-test-context' 'INFO' "adaptive=$($adaptiveSummary.adaptiveEnabled); lowMemory=$($adaptiveSummary.lowMemoryMode); markers=$($adaptiveSummary.markerCount)" $summaryPath))
    }
}

$failCount = @($checks | Where-Object status -eq 'FAIL').Count
$warningCount = @($checks | Where-Object status -eq 'WARNING').Count
$pendingCount = @($checks | Where-Object status -eq 'PENDING').Count
$passCount = @($checks | Where-Object status -eq 'PASS').Count

$status = if ($failCount -gt 0) { 'FAIL' }
elseif ($RequireRuntimeEvidence -and $pendingCount -gt 0) { 'PENDING' }
elseif ($warningCount -gt 0) { 'PASS_WITH_WARNINGS' }
elseif ($pendingCount -gt 0) { 'PENDING' }
else { 'PASS' }

$manual = @(
    'Confirmar câmera/microfone físicos e failover.',
    'No R016.13, manter pelo menos uma fase de cena estática e outra com movimento para interpretar GB/h/CPU/RAM.',
    'Gravar continuamente e conferir data/hora na imagem.',
    'Abrir Gravações e validar fluidez, seek, +/-10 s, velocidade e thumbnails.',
    'Se houver gravação >10 min, atravessar a fronteira da janela de playback.',
    'Se backup estiver configurado, validar um dia anterior (o dia atual não é elegível).',
    'Gerar instalador e testar upgrade/uninstall preservando dados quando essa etapa for executada.'
)

$report = [ordered]@{
    project='CameraGuard'; round='R016'; patch='R016.13'; generatedAt=(Get-Date).ToString('o');
    status=$status; promotionEligible=($status -eq 'PASS'); pass=$passCount; warning=$warningCount; pending=$pendingCount; fail=$failCount;
    buildFinishedUtc=$(if($buildFinishedUtc){$buildFinishedUtc.ToString('o')}else{$null});
    checks=@($checks); performance=$performance; manualChecks=$manual;
    note='Este agregador localiza evidências; não substitui observação física de câmera, áudio e playback.'
}
$report | ConvertTo-Json -Depth 8 | Set-Content $jsonPath -Encoding UTF8
$report | ConvertTo-Json -Depth 8 | Set-Content $latestJson -Encoding UTF8

$lines = New-Object System.Collections.Generic.List[string]
$lines.Add('# CameraGuard — validação integrada')
$lines.Add('')
$lines.Add("**Status:** $status  ")
$lines.Add("**Patch:** R016.13  ")
$lines.Add("**Gerado:** $($report.generatedAt)  ")
$lines.Add("**PASS/WARNING/PENDING/FAIL:** $passCount / $warningCount / $pendingCount / $failCount")
$lines.Add("**Elegível para promoção:** $($report.promotionEligible)  ")
$lines.Add('')
$lines.Add('| Módulo | Estado | Evidência |')
$lines.Add('|---|---|---|')
foreach ($c in $checks) {
    $detail = ([string]$c.detail).Replace('|','/')
    $lines.Add("| $($c.name) | $($c.status) | $detail |")
}
$lines.Add('')
if ($performance) {
    $lines.Add('## Métricas R016.13')
    $lines.Add('')
    $lines.Add("- Duração: $($performance.elapsedMinutes) min")
    $lines.Add("- CPU média total: $($performance.avgTotalCpuPercent)%")
    $lines.Add("- CPU máxima total: $($performance.maxTotalCpuPercent)%")
    $lines.Add("- RAM máxima CameraGuard + FFmpeg: $($performance.maxTotalWorkingSetMB) MB")
    $lines.Add("- Estimativa de armazenamento: $($performance.estimatedGrowthGBPerHour) GB/h")
    $lines.Add("- Gravação adaptativa: $($performance.adaptiveRecordingEnabled); LowMemoryMode: $($performance.lowMemoryMode); perfil: $($performance.motionProfile)")
    $lines.Add('')
}
$lines.Add('## Confirmações físicas que continuam manuais')
foreach ($m in $manual) { $lines.Add("- $m") }
$lines | Set-Content $mdPath -Encoding UTF8
$lines | Set-Content $latestMd -Encoding UTF8

Write-Host "Validação integrada: $status" -ForegroundColor $(if($status -eq 'FAIL'){'Red'}elseif($status -eq 'PASS'){'Green'}else{'Yellow'})
Write-Host "Relatório: $latestMd" -ForegroundColor Cyan
Write-Host "JSON: $latestJson" -ForegroundColor Cyan
if ($failCount -gt 0) { exit 1 }
if ($RequireRuntimeEvidence -and $pendingCount -gt 0) { exit 2 }
if ($RequireRuntimeEvidence -and $warningCount -gt 0) { exit 3 }
