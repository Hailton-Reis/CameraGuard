param(
  [string]$FfmpegExe = $env:CAMERAGUARD_FFMPEG,
  [switch]$SkipSmoke
)
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $Root








$GateDir = Join-Path $Root 'artifacts\gate1'
$BuildLogDir = Join-Path $Root 'artifacts\build-logs'
New-Item -ItemType Directory -Force -Path $GateDir | Out-Null
New-Item -ItemType Directory -Force -Path $BuildLogDir | Out-Null
$Started = Get-Date
$Stamp = $Started.ToString('yyyyMMdd-HHmmss')
$TranscriptPath = Join-Path $BuildLogDir "build-$Stamp.log"
$ResultPath = Join-Path $BuildLogDir "build-$Stamp.json"
$LatestTranscriptPath = Join-Path $BuildLogDir 'latest-build.log'
$LatestResultPath = Join-Path $BuildLogDir 'latest-build.json'
$NativeBuildOutputPath = Join-Path $BuildLogDir "build-$Stamp-native.log"
$LatestNativeBuildOutputPath = Join-Path $BuildLogDir 'latest-native-build.log'
$env:CAMERAGUARD_NATIVE_BUILD_LOG = $NativeBuildOutputPath
$LegacyResultPath = Join-Path $GateDir 'gate1-result.json'
$PublishDir = Join-Path $Root 'publish'
$Status = 'FAIL'
$Failure = $null
$TranscriptStarted = $false
$CurrentStage = 'startup'
$FailedModule = $null
$DiagnosticHint = $null








function Resolve-FailureModule([string]$Stage) {
  switch ($Stage) {
    'prebuild-audit' { return 'source-integrity' }
    'restore-build' { return 'compile' }
    'publish' { return 'packaging' }
    'release-verify' { return 'release-integrity' }
    'smoke-media' { return 'media-pipeline' }
    default { return 'environment-or-orchestration' }
  }
}








function Get-DiagnosticHint([string]$Stage) {
  switch ($Stage) {
    'prebuild-audit' { return 'Verifique hashes/arquivos no source-manifest e o prebuild-audit-result.json.' }
    'restore-build' { return 'Leia o latest-build.log; erros do compilador incluem projeto, arquivo, linha e código CSxxxx.' }
    'publish' { return 'Verifique publish/FFmpeg/code signing/arquivos em uso, publish\\codesign-report.json e o latest-build.log.' }
    'release-verify' { return 'Compare a release com o manifesto e hashes no latest-build.log.' }
    'smoke-media' { return 'Verifique FFmpeg/HLS/fMP4 no latest-build.log; depois consulte player.log no teste integrado.' }
    default { return 'Consulte latest-build.log e latest-build.json.' }
  }
}








function Resolve-Ffmpeg([string]$Explicit) {
  $candidates = @(
    $Explicit,
    $env:CAMERAGUARD_FFMPEG,
    (Join-Path $Root 'ffmpeg\ffmpeg.exe'),
    (Join-Path $Root 'tools\ffmpeg\ffmpeg.exe'),
    (Join-Path $Root '.tools\ffmpeg\ffmpeg.exe')
  ) | Where-Object { $_ }
  foreach ($candidate in $candidates) {
    if (Test-Path $candidate -PathType Leaf) { return (Resolve-Path $candidate).Path }
  }
  $cmd = Get-Command ffmpeg -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }
  return $null
}








function Test-TransientCloudIoError([string]$Message) {
  if ([string]::IsNullOrWhiteSpace($Message)) { return $false }
  return $Message -match '(?i)(semaphore timeout period has expired|the semaphore timeout period has expired|tempo limite do semáforo expirou|cloud file provider|provedor de arquivos de nuvem|device is not ready|dispositivo não está pronto|specified network name is no longer available|nome da rede especificado não está mais disponível|I/O device error|erro de dispositivo de E/S)'
}








function Invoke-PrebuildAuditWithRetry {
  $script = Join-Path $PSScriptRoot 'prebuild-audit.ps1'
  $maxAttempts = 4








  for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
    try {
      & $script
      return
    } catch {
      $message = $_.Exception.Message
      $isTransient = Test-TransientCloudIoError $message
      if (-not $isTransient -or $attempt -ge $maxAttempts) { throw }








      $delaySeconds = 2 * $attempt
      Write-Warning "Falha transitória de I/O no Google Drive durante o prebuild (tentativa $attempt/$maxAttempts): $message"
      Write-Host "Aguardando $delaySeconds s e repetindo somente o prebuild..." -ForegroundColor Yellow
      Start-Sleep -Seconds $delaySeconds
    }
  }
}








function Assert-CameraGuardClosed([string]$Stage) {
  $running = @(Get-Process -Name 'CameraGuard' -ErrorAction SilentlyContinue)
  if ($running.Count -eq 0) { return }








  $pids = ($running | ForEach-Object { $_.Id }) -join ', '
  throw "CameraGuard ainda está aberto (PID(s): $pids) durante $Stage. Feche-o pelo menu da bandeja > Sair. Se a versão antiga não encerrar, finalize CameraGuard.exe uma única vez no Gerenciador de Tarefas e repita o build."
}








try {
  try { Start-Transcript -Path $TranscriptPath -Force | Out-Null; $TranscriptStarted = $true } catch { Write-Warning "Não foi possível iniciar transcript: $($_.Exception.Message)" }








  $FfmpegExe = Resolve-Ffmpeg $FfmpegExe
  if (-not $FfmpegExe) { throw 'FFmpeg não encontrado. Coloque-o em .\ffmpeg\ffmpeg.exe, .\tools\ffmpeg\ffmpeg.exe, PATH, CAMERAGUARD_FFMPEG ou informe -FfmpegExe.' }
  $env:CAMERAGUARD_FFMPEG = $FfmpegExe








  Assert-CameraGuardClosed 'o início do Gate 1'








  $CurrentStage = 'prebuild-audit'
  Write-Host 'Gate 1/5: prebuild audit...' -ForegroundColor Cyan
  Invoke-PrebuildAuditWithRetry








  $CurrentStage = 'restore-build'
  Write-Host 'Gate 2/5: bootstrap + restore + build...' -ForegroundColor Cyan
  & (Join-Path $PSScriptRoot 'bootstrap-build-windows.ps1')








  $CurrentStage = 'publish'
  Write-Host 'Gate 3/5: publish self-contained + FFmpeg + verify...' -ForegroundColor Cyan
  & (Join-Path $PSScriptRoot 'publish-windows.ps1') -FfmpegExe $FfmpegExe -Version '0.16.0'








  $CurrentStage = 'release-verify'
  Write-Host 'Gate 4/5: verificação final da release...' -ForegroundColor Cyan
  & (Join-Path $PSScriptRoot 'verify-release.ps1') -PublishDir $PublishDir -Version '0.16.0'








  if (-not $SkipSmoke) {
    $CurrentStage = 'smoke-media'
    Write-Host 'Gate 5/5: smoke HLS/fMP4...' -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'synthetic-smoke-test.ps1')
  } else {
    Write-Warning 'Smoke test foi explicitamente ignorado com -SkipSmoke.'
  }








  $Status = 'PASS'
  $CurrentStage = 'complete'
  Write-Host 'R016 Gate 1 concluído: build + publish + verificação passaram.' -ForegroundColor Green
  Write-Host ("Executável: " + (Join-Path $PublishDir 'CameraGuard.exe')) -ForegroundColor Cyan
} catch {
  $Failure = $_.Exception.Message
  $FailedModule = Resolve-FailureModule $CurrentStage
  $DiagnosticHint = Get-DiagnosticHint $CurrentStage
  Write-Error $Failure
} finally {
  $dotnetPath = $env:CAMERAGUARD_DOTNET
  $dotnetVersion = $null
  if ($dotnetPath -and (Test-Path $dotnetPath -PathType Leaf)) {
    try { $dotnetVersion = (& $dotnetPath --version 2>$null | Select-Object -First 1) } catch { }
  }
  $result = [ordered]@{
    project = 'CameraGuard'
    round = 'R016'
    patch = 'R016.13'
    gate = 'windows-build-publish'
    status = $Status
    failedStage = $(if ($Status -eq 'PASS') { $null } else { $CurrentStage })
    failedModule = $(if ($Status -eq 'PASS') { $null } else { $FailedModule })
    diagnosticHint = $(if ($Status -eq 'PASS') { $null } else { $DiagnosticHint })
    startedAt = $Started.ToString('o')
    finishedAt = (Get-Date).ToString('o')
    dotnetPath = $dotnetPath
    dotnetVersion = $dotnetVersion
    ffmpegPath = $FfmpegExe
    publishDir = $PublishDir
    smokeSkipped = [bool]$SkipSmoke
    error = $Failure
    transcript = $TranscriptPath
    nativeBuildLog = $NativeBuildOutputPath
    codeSigningRequired = [bool]($env:CAMERAGUARD_REQUIRE_CODESIGN -eq '1')
    codeSigningReport = (Join-Path $PublishDir 'codesign-report.json')
    runtimeDiagnostics = [ordered]@{
      moduleHealth = '%LOCALAPPDATA%\\CameraGuard\\diagnostics\\module-health-latest.json'
      appLog = '%LOCALAPPDATA%\\CameraGuard\\logs\\cameraguard-YYYY-MM-DD.jsonl'
      playbackLog = '%LOCALAPPDATA%\\CameraGuard\\logs\\player.log'
      runtimeFaults = '%LOCALAPPDATA%\\CameraGuard\\logs\\runtime-faults.jsonl'
      catalogMigration = '%LOCALAPPDATA%\\CameraGuard\\diagnostics\\catalog-migration-latest.json'
      storageRootMigration = '%LOCALAPPDATA%\\CameraGuard\\diagnostics\\storage-root-migration-latest.json'
      updateChannel = '%LOCALAPPDATA%\\CameraGuard\\diagnostics\\update-channel-latest.json'
      stagedUpdate = '%LOCALAPPDATA%\\CameraGuard\\updates\\staged-update.json'
    }
  }
  $result | ConvertTo-Json -Depth 4 | Set-Content $ResultPath -Encoding UTF8
  $result | ConvertTo-Json -Depth 4 | Set-Content $LegacyResultPath -Encoding UTF8
  $result | ConvertTo-Json -Depth 4 | Set-Content $LatestResultPath -Encoding UTF8
  if ($TranscriptStarted) { try { Stop-Transcript | Out-Null } catch { } }
  if (Test-Path $NativeBuildOutputPath -PathType Leaf) {
    try {
      Add-Content -Path $TranscriptPath -Value "`r`n===== NATIVE DOTNET OUTPUT =====" -Encoding UTF8
      Get-Content $NativeBuildOutputPath -Encoding UTF8 | Add-Content -Path $TranscriptPath -Encoding UTF8
      Copy-Item $NativeBuildOutputPath $LatestNativeBuildOutputPath -Force
    } catch { }
  }
  if (Test-Path $TranscriptPath -PathType Leaf) {
    try { Copy-Item $TranscriptPath $LatestTranscriptPath -Force } catch { }
  }
}








if ($Status -ne 'PASS') { exit 1 }