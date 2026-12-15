$ErrorActionPreference = 'Stop'
$scriptBytes = [IO.File]::ReadAllBytes($MyInvocation.MyCommand.Path)
if ($scriptBytes.Length -lt 3 -or $scriptBytes[0] -ne 0xEF -or $scriptBytes[1] -ne 0xBB -or $scriptBytes[2] -ne 0xBF) {
  throw 'prebuild-audit.ps1 must stay UTF-8 with BOM for Windows PowerShell 5.1.'
}
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $Root








$required = @(
  'CameraGuard.sln', 'Directory.Build.props', 'global.json', 'source-manifest.json',
  'CameraGuard.App\CameraGuard.App.csproj', 'CameraGuard.App\Program.cs', 'CameraGuard.App\schema_R008.sql',
  'CameraGuard.Core\CameraGuard.Core.csproj',
  'CameraGuard.Infrastructure\CameraGuard.Infrastructure.csproj',
  'CameraGuard.Recording\CameraGuard.Recording.csproj'
)
$missing = @($required | Where-Object { -not (Test-Path (Join-Path $Root $_) -PathType Leaf) })
if ($missing.Count) { throw "Arquivos obrigatórios ausentes: $($missing -join ', ')" }








$projects = @(Get-ChildItem $Root -Filter '*.csproj' -Recurse -File)
foreach ($project in $projects) {
  [xml]$xml = Get-Content $project.FullName -Encoding UTF8
  $text = Get-Content $project.FullName -Raw -Encoding UTF8
  if ($text -match '\.\.\\\.\.\\CODIGO') { throw "Projeto ainda depende do histórico CODIGO: $($project.FullName)" }
  foreach ($ref in @($xml.Project.ItemGroup.ProjectReference)) {
    if (-not $ref) { continue }
    $include = [string]$ref.Include
    if (-not $include) { continue }
    $target = [IO.Path]::GetFullPath((Join-Path $project.DirectoryName $include))
    if (-not (Test-Path $target -PathType Leaf)) { throw "ProjectReference quebrada: $include em $($project.Name)" }
  }
}








$sourceProjectDirs = @('CameraGuard.App','CameraGuard.Core','CameraGuard.Infrastructure','CameraGuard.Recording')
$cs = @(
  foreach ($sourceProjectDir in $sourceProjectDirs) {
    Get-ChildItem (Join-Path $Root $sourceProjectDir) -Filter '*.cs' -Recurse -File |
      Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
  }
)
if ($cs.Count -lt 30) { throw "Snapshot de fontes parece incompleto: apenas $($cs.Count) arquivos .cs." }


# Antes de avaliar contratos textuais, confirme que a cópia local corresponde ao
# source-manifest atual. O Google Drive Desktop pode sincronizar o auditor antes dos
# fontes; nesse caso uma árvore mista geraria dezenas de falsos erros de contrato.
$earlyManifestPath = Join-Path $Root 'source-manifest.json'
try {
  $earlyManifest = Get-Content $earlyManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
  $syncErrors = New-Object System.Collections.Generic.List[string]
  foreach ($entry in @($earlyManifest.files)) {
    $relative = [string]$entry.path
    if ([string]::IsNullOrWhiteSpace($relative)) { continue }
    $candidate = Join-Path $Root ($relative -replace '/', '\')
    if (-not (Test-Path $candidate -PathType Leaf)) {
      $syncErrors.Add("ausente: $relative")
      continue
    }
    $info = Get-Item $candidate
    if ($null -ne $entry.bytes -and [long]$entry.bytes -ne [long]$info.Length) {
      $syncErrors.Add("tamanho divergente: $relative ($($info.Length) != $($entry.bytes))")
      continue
    }
    if (-not [string]::IsNullOrWhiteSpace([string]$entry.sha256)) {
      $actual = (Get-FileHash $candidate -Algorithm SHA256).Hash.ToLowerInvariant()
      $expected = ([string]$entry.sha256).ToLowerInvariant()
      if ($actual -ne $expected) { $syncErrors.Add("hash divergente: $relative") }
    }
  }
  if ($syncErrors.Count) {
    $preview = @($syncErrors | Select-Object -First 12) -join '; '
    $more = if ($syncErrors.Count -gt 12) { "; +$($syncErrors.Count - 12) divergência(s)" } else { '' }
    throw "Snapshot local ainda não está sincronizado/coerente com source-manifest. Aguarde o Google Drive Desktop concluir a sincronização e execute novamente. Divergências: $preview$more"
  }
} catch {
  if ($_.Exception.Message -like 'Snapshot local ainda não está sincronizado/coerente*') { throw }
  throw "Não foi possível validar a coerência local com source-manifest antes dos contratos: $($_.Exception.Message)"
}








# Contratos cruzados críticos: protegem contra regressões de merge entre hardenings.
$coordinatorPath = Join-Path $Root 'CameraGuard.Recording\RecorderCoordinator.cs'
$selectorPath = Join-Path $Root 'CameraGuard.Recording\FFmpeg\EncoderSelector.cs'
$settingsViewPath = Join-Path $Root 'CameraGuard.App\SettingsView.cs'
$storageMigrationPath = Join-Path $Root 'CameraGuard.Infrastructure\Storage\StorageRootMigrationService.cs'
$preflightPath = Join-Path $Root 'CameraGuard.App\Diagnostics\PreflightService.cs'
$mainFormPath = Join-Path $Root 'CameraGuard.App\MainForm.cs'
$appContextPath = Join-Path $Root 'CameraGuard.App\CameraGuardApplicationContext.cs'
$coordinatorText = Get-Content $coordinatorPath -Raw -Encoding UTF8
$selectorText = Get-Content $selectorPath -Raw -Encoding UTF8
$settingsViewText = Get-Content $settingsViewPath -Raw -Encoding UTF8
$storageMigrationText = Get-Content $storageMigrationPath -Raw -Encoding UTF8
$preflightText = Get-Content $preflightPath -Raw -Encoding UTF8
$mainFormText = Get-Content $mainFormPath -Raw -Encoding UTF8
$appContextText = Get-Content $appContextPath -Raw -Encoding UTF8
$singleInstanceText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Application\SingleInstanceGuard.cs') -Raw -Encoding UTF8
$programTextEarly = Get-Content (Join-Path $Root 'CameraGuard.App\Program.cs') -Raw -Encoding UTF8
$startupRegistrationText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Application\StartupRegistrationService.cs') -Raw -Encoding UTF8
$prepareReleaseText = Get-Content (Join-Path $Root 'scripts\prepare-windows-release.ps1') -Raw -Encoding UTF8








$contractErrors = New-Object System.Collections.Generic.List[string]
if ($coordinatorText -notmatch 'private\s+string\?\s+_currentEncoderName\s*;') { $contractErrors.Add('RecorderCoordinator sem campo _currentEncoderName') }
if ($coordinatorText -notmatch 'private\s+int\s+_unexpectedRecoveryInProgress\s*;') { $contractErrors.Add('RecorderCoordinator sem guard _unexpectedRecoveryInProgress') }
if ($coordinatorText -notmatch '_currentEncoderName\s*=\s*encoder\.FfmpegName\s*;') { $contractErrors.Add('RecorderCoordinator não registra encoder ativo') }
if ($coordinatorText -notmatch 'RecoverAfterUnexpectedExitAsync\s*\(') { $contractErrors.Add('RecorderCoordinator sem RecoverAfterUnexpectedExitAsync') }
if ($coordinatorText -notmatch 'bool\s+quarantineEncoderWhenDevicesAreStable\s*=\s*false') { $contractErrors.Add('RecoverAfterUnexpectedExitAsync sem parâmetro de quarentena de encoder') }
if ($coordinatorText -notmatch 'string\s+recoveryCause\s*=\s*"unexpected-exit"') { $contractErrors.Add('RecoverAfterUnexpectedExitAsync sem causa explícita de recovery') }
if ($coordinatorText -notmatch 'MarkRuntimeFailure\(failedEncoder\)') { $contractErrors.Add('quarentena de encoder não integrada ao recovery') }
if ($selectorText -notmatch 'ProbeEncoderAsync') { $contractErrors.Add('EncoderSelector sem probe real') }
if ($selectorText -notmatch 'MarkRuntimeFailure') { $contractErrors.Add('EncoderSelector sem quarentena de runtime') }
if ($selectorText -notmatch 'EncoderSelectionDiagnostics' -or $selectorText -notmatch 'UsedFallbackCodec') { $contractErrors.Add('EncoderSelector sem diagnóstico explícito de fallback') }
if ($selectorText -notmatch 'BuildCandidateOrder\(string\s+normalizedPreference,\s*RecordingSettings\?\s+settings\)' -or $selectorText -notmatch 'hardwareFirst') { $contractErrors.Add('Seleção de encoder não diferencia modo normal de CFTV/baixo consumo') }
# Contrato estrutural da pasta base: a UI compacta pode mudar largura/rótulos, mas deve
# continuar oferecendo TextBox editável, validar o valor digitado e agendar a migração segura.
# Durante os ensaios R016.13, um override runtime pode apontar a raiz ativa para o Drive
# sem persistir esse caminho como configuração definitiva.
if ($settingsViewText -notmatch 'private\s+readonly\s+TextBox\s+_root\s*=\s*new\(\)' -or
    $settingsViewText -notmatch 'var\s+requestedRoot\s*=\s*_runtimeStorageRootOverride\s*\?\?\s*_root\.Text\.Trim\(\)' -or
    $settingsViewText -notmatch 'QueueAsync\(currentRootFull,\s*requestedRootFull\)') {
  $contractErrors.Add('UI não permite informar a pasta base nem respeita o override temporário de teste')
}
if ($programTextEarly -notmatch 'TryResolveProjectDriveTestRuntime' -or
    $programTextEarly -notmatch 'TEST_MODE_DRIVE\.flag' -or
    $programTextEarly -notmatch 'TESTES_RUNTIME' -or
    $programTextEarly -notmatch 'effectiveStorageRoot\s*=\s*testRuntime\?\.LocalSpoolRootDirectory\s*\?\?\s*settings\.Storage\.RootDirectory' -or
    $programTextEarly -notmatch 'new\s+StorageLayout\(effectiveStorageRoot\)' -or
    $programTextEarly -notmatch 'new\s+RecordingLibraryService\(effectiveStorageRoot') {
  $contractErrors.Add('Modo de teste Drive não redireciona storage/library de forma temporária')
}
if ($programTextEarly -notmatch 'runtimeArtifactsRoot' -or
    $programTextEarly -notmatch 'Diagnosticos' -or
    $programTextEarly -notmatch 'JsonLineAppLogger\(Path\.Combine\(runtimeArtifactsRoot,\s*"Logs"\)\)' -or
    $settingsViewText -notmatch 'MODO DE TESTE') {
  $contractErrors.Add('Modo de teste Drive não centraliza diagnóstico/logs nem sinaliza override na UI')
}

if ($startupRegistrationText -notmatch 'RemoveIfMatches\(string\s+executablePath\)' -or
    $programTextEarly -notmatch 'testRuntime\s+is\s+null[\s\S]{0,220}startup\.Apply' -or
    $programTextEarly -notmatch 'startup\.RemoveIfMatches\(executablePath\)' -or
    $programTextEarly -notmatch 'testRuntime\s+is\s+null\s*&&\s*settings\.Application\.AutoStartRecording') {
  $contractErrors.Add('Modo de teste Drive pode contaminar o startup real do Windows ou iniciar gravação automaticamente')
}
if ($settingsViewText -notmatch '_startWithWindows\.Enabled\s*=\s*string\.IsNullOrWhiteSpace\(_runtimeStorageRootOverride\)' -or
    $settingsViewText -notmatch '_autoStartRecording\.Enabled\s*=\s*string\.IsNullOrWhiteSpace\(_runtimeStorageRootOverride\)' -or
    $settingsViewText -notmatch 'if\s*\(string\.IsNullOrWhiteSpace\(_runtimeStorageRootOverride\)\)[\s\S]{0,180}_startup\.Apply') {
  $contractErrors.Add('UI do modo de teste ainda pode alterar Iniciar com Windows/AutoStart da instalação real')
}
if ($storageMigrationText -notmatch 'storage\.root\.migration\.adopted-existing' -or
    $storageMigrationText -notmatch '!sourceHasRecordings\s*&&\s*targetHasRecordings' -or
    $storageMigrationText -notmatch 'CountTree\(destinationRecordings\)') {
  $contractErrors.Add('Migração de raiz não suporta adoção segura de Gravacoes já movida')
}
if ($preflightText -notmatch 'forceReprobe:\s*true') { $contractErrors.Add('Preflight não força reprobe real') }
if ($prepareReleaseText -notmatch 'Invoke-PrebuildAuditWithRetry' -or $prepareReleaseText -notmatch 'Test-TransientCloudIoError') { $contractErrors.Add('Gate 1 sem retry seletivo para falha transitória de I/O do Google Drive') }








$runnerPath = Join-Path $Root 'CameraGuard.Recording\FFmpeg\FfmpegProcessRunner.cs'
$runnerText = Get-Content $runnerPath -Raw -Encoding UTF8
if ($runnerText -notmatch 'record\s+FfmpegExitEvent\s*\(') { $contractErrors.Add('FfmpegProcessRunner sem evento de saída identificado por geração') }
if ($runnerText -notmatch 'CurrentGeneration') { $contractErrors.Add('FfmpegProcessRunner sem geração atual') }
if ($runnerText -notmatch 'Task\.Delay\(TimeSpan\.FromMilliseconds\(150\)') { $contractErrors.Add('FfmpegProcessRunner sem janela de falha imediata de startup') }
if ($runnerText -notmatch 'startupState' -or $runnerText -notmatch 'CompareExchange\(ref startupState, -1, 0\)') { $contractErrors.Add('FfmpegProcessRunner sem supressão de Exited durante startup') }
# R015.9: o FFmpeg principal precisa do mesmo cleanup bounded aplicado aos probes auxiliares.
if ($runnerText -notmatch 'KillAndWaitBoundedAsync') { $contractErrors.Add('FfmpegProcessRunner sem helper de cleanup bounded') }
if ($runnerText -notmatch 'new\s+CancellationTokenSource\(TimeSpan\.FromSeconds\(2\)\)') { $contractErrors.Add('FfmpegProcessRunner sem limite de 2 s no wait pós-kill') }
if ($runnerText -notmatch 'catch\s*\(OperationCanceledException\)' -or $runnerText -notmatch 'callerCancelled') { $contractErrors.Add('FfmpegProcessRunner não limpa processo filho antes de propagar cancelamento') }
if ($runnerText -match 'WaitForExitAsync\(CancellationToken\.None\)') { $contractErrors.Add('FfmpegProcessRunner ainda possui wait pós-kill sem limite') }








# R015.10: depois do commit de parada, cleanup crítico não pode depender do token do chamador.
if ($coordinatorText -notmatch 'cancellationToken\.ThrowIfCancellationRequested\(\)[\s\S]{0,300}_intentionalStop\s*=\s*true') { $contractErrors.Add('StopAsync não estabelece fronteira explícita antes do commit de parada') }
if ($coordinatorText -notmatch '_runner\.StopGracefullyAsync\(TimeSpan\.FromSeconds\(8\),CancellationToken\.None\)') { $contractErrors.Add('StopAsync ainda permite cancelamento do chamador interromper cleanup do FFmpeg') }
if ($coordinatorText -notmatch 'FinalizeCurrentEpochAsync\(stopFailure is not null,CancellationToken\.None\)') { $contractErrors.Add('StopAsync ainda permite cancelar finalização da epoch após commit') }
if ($coordinatorText -notmatch 'FinalizeCurrentSessionAsync\([\s\S]{0,180}CancellationToken\.None\)') { $contractErrors.Add('StopAsync ainda permite cancelar finalização da sessão após commit') }
if ($coordinatorText -notmatch 'recording\.stop\.cleanup-warning') { $contractErrors.Add('StopAsync não registra falha parcial de cleanup') }
if ($mainFormText -notmatch 'StopForExitAsync\(CancellationToken\s+cancellationToken\s*=\s*default\)') { $contractErrors.Add('MainForm não recebe token de shutdown em StopForExitAsync') }
if ($mainFormText -notmatch '_recorder\.StopAsync\(cancellationToken\)') { $contractErrors.Add('MainForm não repassa token de shutdown ao coordinator') }
if ($appContextText -notmatch 'Task\.Run\([\s\S]{0,320}_mainForm\.StopForExitAsync\(cts\.Token\)[\s\S]{0,320}CancellationToken\.None\)[\s\S]{0,160}\.Wait\(cts\.Token\)') { $contractErrors.Add('ApplicationContext não limita espera de shutdown sem cancelar o agendamento da limpeza') }








# R015.20: uma MainForm descartada nunca pode deixar NotifyIcon/menu vivos.
if ($appContextText -notmatch 'private\s+int\s+_exitStarted\s*;') { $contractErrors.Add('ApplicationContext sem guard atômico de saída') }
if ($appContextText -notmatch '_mainForm\.FormClosed\s*\+=\s*OnMainFormClosed') { $contractErrors.Add('ApplicationContext sem rede de segurança para FormClosed') }
if ($appContextText -notmatch 'private\s+void\s+DisposeTray\(\)') { $contractErrors.Add('ApplicationContext sem cleanup centralizado da bandeja') }
if ($appContextText -notmatch '_tray\.ContextMenuStrip\s*=\s*null') { $contractErrors.Add('ApplicationContext não desconecta menu antes de descartar NotifyIcon') }
if ($appContextText -notmatch 'e\.Cancel\s*=\s*true;[\s\S]{0,160}QueueExitWithoutPrompt\(\)') { $contractErrors.Add('X parado ainda pode descartar MainForm antes do fluxo centralizado de saída') }








# R015.22: relaunch imediato deve tolerar o cleanup final após janela/tray desaparecerem.
if ($singleInstanceText -notmatch 'WaitOne\(grace\)') { $contractErrors.Add('SingleInstanceGuard não aguarda cleanup da instância anterior') }
if ($singleInstanceText -notmatch 'AbandonedMutexException') { $contractErrors.Add('SingleInstanceGuard não recupera mutex abandonado') }
if ($programTextEarly -notmatch 'relaunchGracePeriod:\s*TimeSpan\.FromSeconds\(5\)') { $contractErrors.Add('Program não aplica janela de relaunch de 5 s') }
if ($programTextEarly -notmatch 'ainda está aberto ou finalizando') { $contractErrors.Add('Mensagem de segunda instância não distingue cleanup em andamento') }








if ($coordinatorText -notmatch 'private\s+long\s+_currentRunnerGeneration\s*;') { $contractErrors.Add('RecorderCoordinator sem geração atual do FFmpeg') }
if ($coordinatorText -notmatch 'private\s+long\s+_expectedExitGeneration\s*;') { $contractErrors.Add('RecorderCoordinator sem supressão de saída esperada por geração') }
if ($coordinatorText -notmatch 'exit\.Generation\s*!=\s*runnerGeneration') { $contractErrors.Add('RecorderCoordinator não usa geração autoritativa do runner para filtrar eventos atrasados') }
if ($coordinatorText -notmatch 'StopRunnerForPlannedRestartAsync') { $contractErrors.Add('restarts planejados não centralizados') }
if ($coordinatorText -notmatch 'ShouldFailSessionBecausePipelineIsDown') { $contractErrors.Add('falhas de restart em background podem deixar sessão fantasma') }
if ($coordinatorText -notmatch 'fragment\.sync\.failed.*monitor continuará ativo') { $contractErrors.Add('watchdog de fragments ainda pode morrer após erro transitório') }








# Contratos de lifecycle para probes auxiliares FFmpeg (R015.7).
# R015.12: R015.8 substituiu o WaitForExitAsync(CancellationToken.None) por wait bounded com cleanupCts.Token;
# o contrato R015.7 valida kill/árvore, e o bloco R015.8 abaixo valida o wait/drain bounded.
$discoveryPath = Join-Path $Root 'CameraGuard.Recording\Devices\FfmpegDeviceDiscovery.cs'
$capabilitiesPath = Join-Path $Root 'CameraGuard.Recording\FFmpeg\DeviceCapabilitiesProbe.cs'
$discoveryText = Get-Content $discoveryPath -Raw -Encoding UTF8
$capabilitiesText = Get-Content $capabilitiesPath -Raw -Encoding UTF8








if ($discoveryText -notmatch 'CancelAfter\(TimeSpan\.FromSeconds\(10\)\)') { $contractErrors.Add('FfmpegDeviceDiscovery sem timeout de 10 s') }
if ($discoveryText -notmatch 'KillProbeProcessAsync\(process\)' -or $discoveryText -notmatch 'Kill\(entireProcessTree:\s*true\)') { $contractErrors.Add('FfmpegDeviceDiscovery sem kill/cleanup do processo filho') }
if ($discoveryText -notmatch 'StandardError\.ReadToEndAsync\(\)' -or $discoveryText -notmatch 'StandardOutput\.ReadToEndAsync\(\)') { $contractErrors.Add('FfmpegDeviceDiscovery ainda acopla drains de stdout/stderr ao token do chamador') }








if ($capabilitiesText -notmatch 'CancelAfter\(TimeSpan\.FromSeconds\(10\)\)') { $contractErrors.Add('DeviceCapabilitiesProbe sem timeout de 10 s') }
if ($capabilitiesText -notmatch 'KillProbeProcessAsync\(process\)' -or $capabilitiesText -notmatch 'Kill\(entireProcessTree:\s*true\)') { $contractErrors.Add('DeviceCapabilitiesProbe sem kill/cleanup do processo filho') }
if ($capabilitiesText -notmatch 'StandardError\.ReadToEndAsync\(\)' -or $capabilitiesText -notmatch 'StandardOutput\.ReadToEndAsync\(\)') { $contractErrors.Add('DeviceCapabilitiesProbe ainda acopla drains de stdout/stderr ao token do chamador') }








if ($selectorText -notmatch 'CancelAfter\(TimeSpan\.FromSeconds\(8\)\)') { $contractErrors.Add('EncoderSelector sem timeout de 8 s nos probes auxiliares') }
if ($selectorText -notmatch 'KillProbeProcessAsync\(process\)' -or $selectorText -notmatch 'Kill\(entireProcessTree:\s*true\)') { $contractErrors.Add('EncoderSelector sem kill/cleanup dos processos de probe') }
if ($selectorText -notmatch 'StandardOutput\.ReadToEndAsync\(\)' -or $selectorText -notmatch 'StandardError\.ReadToEndAsync\(\)') { $contractErrors.Add('EncoderSelector ainda acopla drains de stdout/stderr ao token do chamador') }
















# R015.8: o próprio cleanup não pode transformar um timeout em espera infinita.
foreach ($probe in @(
    @{ Name='FfmpegDeviceDiscovery'; Text=$discoveryText },
    @{ Name='DeviceCapabilitiesProbe'; Text=$capabilitiesText },
    @{ Name='EncoderSelector'; Text=$selectorText }
)) {
  if ($probe.Text -notmatch 'new\s+CancellationTokenSource\(TimeSpan\.FromSeconds\(2\)\)') { $contractErrors.Add("$($probe.Name) sem limite de 2 s para WaitForExit do cleanup") }
  if ($probe.Text -notmatch 'DrainProbeOutputAsync') { $contractErrors.Add("$($probe.Name) sem drain bounded de stdout/stderr") }
  if ($probe.Text -notmatch 'Task\.WhenAny\(' -or $probe.Text -notmatch 'Task\.Delay\(TimeSpan\.FromSeconds\(2\),\s*CancellationToken\.None\)') { $contractErrors.Add("$($probe.Name) sem limite de 2 s no drain pós-kill") }
}
















# R015.21: auditoria ampla de integridade operacional.
$powerText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Power\PowerManager.cs') -Raw -Encoding UTF8
$dailyManifestText = Get-Content (Join-Path $Root 'CameraGuard.Recording\Timeline\DailyManifestRepairService.cs') -Raw -Encoding UTF8
$sqliteText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Catalog\SqliteCatalogRepository.cs') -Raw -Encoding UTF8
$fragmentSyncText = Get-Content (Join-Path $Root 'CameraGuard.Recording\Timeline\FragmentCatalogSynchronizer.cs') -Raw -Encoding UTF8
$firstRunText = Get-Content (Join-Path $Root 'CameraGuard.App\FirstRunForm.cs') -Raw -Encoding UTF8
$settingsViewText = Get-Content (Join-Path $Root 'CameraGuard.App\SettingsView.cs') -Raw -Encoding UTF8
$programText = Get-Content (Join-Path $Root 'CameraGuard.App\Program.cs') -Raw -Encoding UTF8
$rolloverText = Get-Content (Join-Path $Root 'CameraGuard.Recording\Timeline\DayRolloverService.cs') -Raw -Encoding UTF8
$protectionText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Protection\ProtectedRangeService.cs') -Raw -Encoding UTF8
$supportText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Diagnostics\SupportBundleService.cs') -Raw -Encoding UTF8
$retentionText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Storage\RetentionService.cs') -Raw -Encoding UTF8
$hardwareValidationText = Get-Content (Join-Path $Root 'scripts\hardware-validation.ps1') -Raw -Encoding UTF8








if ($powerText -notmatch 'CameraGuard\.PowerRequest' -or $powerText -notmatch 'releaseSignal\.Wait\(\)') { $contractErrors.Add('PowerManager não mantém SetThreadExecutionState na mesma thread dedicada') }
if ($dailyManifestText -notmatch '_rebuildGate' -or $dailyManifestText -notmatch 'FragmentStartedAtUtc') { $contractErrors.Add('Manifest diário sem serialização/ordenação cronológica R015.21') }
if ($dailyManifestText -notmatch 'hasSequenceGap' -or $dailyManifestText -notmatch '#EXT-X-DISCONTINUITY') { $contractErrors.Add('Manifest diário não trata lacunas entre fragments retidos') }
if ($sqliteText -notmatch 's\.ended_at_utc IS NOT NULL') { $contractErrors.Add('Retenção ainda pode selecionar sessão ativa') }
if ($retentionText -notmatch '_runGate') { $contractErrors.Add('Retenção sem serialização contra duas limpezas concorrentes') }
if ($sqliteText -notmatch 'ORDER BY f\.started_at_utc ASC') { $contractErrors.Add('Playback diário ainda ordena apenas por sequence_no de epoch') }
if ($fragmentSyncText -notmatch 'SqliteExtendedErrorCode == 2067') { $contractErrors.Add('FragmentCatalogSynchronizer ainda mascara qualquer constraint SQLite') }
if ($fragmentSyncText -notmatch 'ParseFragmentSequence') { $contractErrors.Add('FragmentCatalogSynchronizer ainda renumera fragmentos quando há lacuna no manifest') }
if ($fragmentSyncText -notmatch '_lastProcessedSequence' -or
    $fragmentSyncText -notmatch '_lastManifestStamp' -or
    $fragmentSyncText -notmatch 'previousStamp == manifestStamp' -or
    $fragmentSyncText -notmatch 'File\.ReadLines\(manifestPath\)' -or
    $fragmentSyncText -notmatch 'ForgetEpoch') {
  $contractErrors.Add('FragmentCatalogSynchronizer voltou a reler/materializar/reinserir todo o histórico sem watermark incremental')
}
if ($firstRunText -match 'GetTempPath\(') { $contractErrors.Add('First-run ainda usa TEMP como destino de mídia') }
if ($settingsViewText -notmatch 'QueueAsync\(currentRootFull,\s*requestedRootFull\)' -or
    $settingsViewText -notmatch 'rootChanged') {
  $contractErrors.Add('Alteração da pasta base não está protegida pela migração de catálogo')
}
if ($programText -notmatch 'NormalizeLegacyRecordingRoot') { $contractErrors.Add('Program sem migração do padrão CameraGuard\\Gravacoes legado') }
if ($coordinatorText -notmatch 'DrainPreviousSessionTasksAsync') { $contractErrors.Add('Nova sessão pode iniciar antes dos monitores antigos encerrarem') }
if ($coordinatorText -notmatch 'EnsureSessionDayMatchesAsync') { $contractErrors.Add('Coordinator sem barreira de virada de dia antes de nova epoch') }
if ($coordinatorText -notmatch 'GetInvocationList\(\)') { $contractErrors.Add('StatusChanged ainda permite exceção de UI derrubar o motor') }
if ($coordinatorText -notmatch 'ReturnToPreferredCamera') { $contractErrors.Add('Configuração ReturnToPreferredCamera continua ignorada') }
if ($coordinatorText -notmatch 'RecoverFromDetectedCameraLossAsync') { $contractErrors.Add('Perda de câmera detectada ainda depende apenas de exit/watchdog tardio') }
if ($coordinatorText -notmatch 'EnsureDiskReserveAsync') { $contractErrors.Add('Coordinator sem barreira de reserva mínima de disco') }
if ($rolloverText -notmatch 'private\s+Task\?\s+_loop' -or $rolloverText -notmatch 'GetInvocationList\(\)') { $contractErrors.Add('DayRollover sem lifecycle/assinantes robustos') }
if ($protectionText -notmatch 'Func<int>') { $contractErrors.Add('Duração de proteção ainda fica congelada até reiniciar') }
if ($preflightText -notmatch 'CancelAfter\(TimeSpan\.FromSeconds\(12\)\)') { $contractErrors.Add('Preflight ainda pode deixar processo FFmpeg pendurado') }
if ($supportText -notmatch '@device_') { $contractErrors.Add('Bundle de suporte sem redação genérica de IDs DirectShow') }
if ($mainFormText -notmatch 'IsDisposed\s*\|\|\s*Disposing\s*\|\|\s*!IsHandleCreated') { $contractErrors.Add('MainForm ainda possui race de BeginInvoke após dispose') }
if ($runnerText -notmatch 'GetInvocationList\(\)') { $contractErrors.Add('FfmpegProcessRunner ainda deixa subscriber externo escapar do callback') }
if ($hardwareValidationText -notmatch 'TimeoutSeconds') { $contractErrors.Add('Harness de hardware ainda tem wait nativo sem timeout') }
$verifyReleaseText = Get-Content (Join-Path $Root 'scripts\verify-release.ps1') -Raw -Encoding UTF8
$installerText = Get-Content (Join-Path $Root 'installer\CameraGuard.iss') -Raw -Encoding UTF8
if ($verifyReleaseText -notmatch 'Test-ExistingReleaseManifest' -or $verifyReleaseText -notmatch 'arquivo não declarado no manifesto') { $contractErrors.Add('verify-release ainda recria manifesto sem validar integridade da cópia') }
if ($verifyReleaseText -notmatch 'Assert-SafeRelativePath') { $contractErrors.Add('verify-release não valida caminhos do manifesto') }
if ($installerText -notmatch '\[UninstallRun\]' -or $installerText -notmatch 'CurrentVersion\\Run' -or $installerText -notmatch 'RunOnceId:\s*"RemoveCameraGuardAutoStart"') { $contractErrors.Add('Instalador não remove auto-start residual de forma idempotente no uninstall') }
















# R015.23: loops de background não podem capturar o SynchronizationContext WinForms,
# e o cleanup depois de Application.Run precisa ser sempre limitado.
$batteryText = Get-Content (Join-Path $Root 'CameraGuard.App\Safety\BatterySafetyService.cs') -Raw -Encoding UTF8
$maintenanceText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Maintenance\MaintenanceService.cs') -Raw -Encoding UTF8
$rolloverTextR01523 = Get-Content (Join-Path $Root 'CameraGuard.Recording\Timeline\DayRolloverService.cs') -Raw -Encoding UTF8
if ($batteryText -notmatch '_loop\s*=\s*Task\.Run\(\(\)\s*=>\s*RunAsync') { $contractErrors.Add('BatterySafetyService ainda captura contexto de UI no loop') }
if ($maintenanceText -notmatch '_task\s*=\s*Task\.Run\(\(\)\s*=>\s*RunAsync') { $contractErrors.Add('MaintenanceService ainda captura contexto de UI no loop') }
if ($rolloverTextR01523 -notmatch '_loop\s*=\s*Task\.Run\(\(\)\s*=>\s*RunAsync') { $contractErrors.Add('DayRolloverService ainda captura contexto de UI no loop') }
if ($coordinatorText -notmatch '_monitorTask\s*=\s*Task\.Run\(' -or $coordinatorText -notmatch '_fragmentSyncTask\s*=\s*Task\.Run\(') { $contractErrors.Add('Monitores do RecorderCoordinator ainda podem capturar contexto WinForms') }
if ($programText -notmatch 'DisposeAsyncBounded' -or $programText -notmatch 'cleanup\.Wait\(timeout\)') { $contractErrors.Add('Program sem limite de tempo no cleanup pós-message-loop') }
if ($programText -match 'DisposeAsync\(\)\.AsTask\(\)\.GetAwaiter\(\)\.GetResult\(\)') { $contractErrors.Add('Program ainda possui DisposeAsync síncrono ilimitado no shutdown') }








# R015.24+: invariantes de eficiência/HLS sem congelar valores que patches posteriores reduzem.
$captureBuilderText = Get-Content (Join-Path $Root 'CameraGuard.Recording\FFmpeg\FfmpegCaptureCommandBuilder.cs') -Raw -Encoding UTF8
if ($captureBuilderText -match '"-rtbufsize",\s*"512M"') { $contractErrors.Add('Captura regrediu para buffer DirectShow 512M') }
if ($captureBuilderText -match '"-thread_queue_size",\s*"1024"') { $contractErrors.Add('Fila DirectShow regrediu para 1024') }
if ($captureBuilderText -notmatch 'hls_fmp4_init_filename[\s\S]{0,120}Path\.Combine\(epochDirectory,\s*"init\.mp4"\)') { $contractErrors.Add('init.mp4 fMP4 ainda não é gravado dentro da epoch') }
# No perfil normal, HEVC por software continua antes do fallback H.264; no modo
# CFTV/baixo consumo, os encoders H.264 por hardware precedem software pesado.
$normalPolicyPos = $selectorText.IndexOf('// Nos perfis normais, HEVC continua sendo respeitado como codec antes de H.264.')
$lowMemoryPolicyPos = $selectorText.IndexOf('// Em CFTV/PC fraco, qualquer encoder por hardware é preferível a x265 por CPU.')
if ($normalPolicyPos -lt 0 -or $lowMemoryPolicyPos -lt 0 -or
    $selectorText -notmatch 'hardwareFirst[\s\S]{0,1600}EncoderKind\.H264Amf[\s\S]{0,800}EncoderKind\.H264Software[\s\S]{0,400}EncoderKind\.HevcSoftware') {
  $contractErrors.Add('Política de fallback não prioriza hardware/leveza no modo CFTV sem preservar HEVC nos perfis normais')
}
if ($selectorText -notmatch 'VideoMaxBitrateKbps' -or $selectorText -notmatch '"-maxrate",\s*maxArg') { $contractErrors.Add('Encoder sem limite de bitrate configurável') }
if ($dailyManifestText -notmatch 'if \(!File\.Exists\(initFull\)\)[\s\S]{0,80}continue') { $contractErrors.Add('Manifest diário ainda publica fragments fMP4 sem init segment') }
if ($coordinatorText -notmatch 'Encoder:\s*\{encoder\.FfmpegName\}') { $contractErrors.Add('UI/status não expõe encoder ativo para diagnóstico de desempenho') }
















# R015.25: eficiência/memória, qualidade configurável e playback snapshot.
$appSettingsText = Get-Content (Join-Path $Root 'CameraGuard.Core\Configuration\AppSettings.cs') -Raw -Encoding UTF8
$settingsStoreText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Configuration\SettingsStore.cs') -Raw -Encoding UTF8
$settingsViewTextR01525 = Get-Content (Join-Path $Root 'CameraGuard.App\SettingsView.cs') -Raw -Encoding UTF8
$libraryText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Storage\RecordingLibraryService.cs') -Raw -Encoding UTF8
$captureText = Get-Content (Join-Path $Root 'CameraGuard.Recording\FFmpeg\FfmpegCaptureCommandBuilder.cs') -Raw -Encoding UTF8
if ($captureText -match '"-rtbufsize",\s*"(256|512)M"' -or $captureText -match '"-thread_queue_size",\s*"(512|1024)"') { $contractErrors.Add('R015.27: buffers DirectShow voltaram a patamar excessivo') }
if ($captureText -notmatch 'encoder\.BuildArguments\(r\)') { $contractErrors.Add('R015.25: captura não repassa qualidade/bitrate ao encoder') }
# A versão da configuração pode avançar em patches posteriores; R016.1 valida apenas os campos de retenção.
if ($appSettingsText -notmatch 'VideoBitrateKbps' -or $appSettingsText -notmatch 'VideoMaxBitrateKbps' -or $appSettingsText -notmatch 'QualityPreset') { $contractErrors.Add('R015.25: modelo de qualidade/bitrate incompleto') }
# A UX R016.13 resume os nomes e esconde detalhes sob demanda. Valide os controles e
# a seção avançada, não os rótulos históricos da R015.25.
if ($settingsViewTextR01525 -notmatch 'private\s+readonly\s+ComboBox\s+_quality\s*=\s*new\(\)' -or
    $settingsViewTextR01525 -notmatch 'private\s+readonly\s+NumericUpDown\s+_videoBitrate\s*=\s*new\(\)' -or
    $settingsViewTextR01525 -notmatch 'private\s+readonly\s+NumericUpDown\s+_videoMaxBitrate\s*=\s*new\(\)' -or
    $settingsViewTextR01525 -notmatch 'private\s+readonly\s+NumericUpDown\s+_fragmentSeconds\s*=\s*new\(\)' -or
    $settingsViewTextR01525 -notmatch 'Ajustes avançados' -or
    $settingsViewTextR01525 -notmatch 'AddSetting\(advanced,\s*"Vídeo alvo / máximo"' -or
    $settingsViewTextR01525 -notmatch 'AddSetting\(advanced,\s*"Fragmento \(s\)"') { $contractErrors.Add('R015.25: UI de gravação não expõe qualidade avançada') }
if ($libraryText -notmatch 'CreatePlaybackWindowSnapshot' -or $libraryText -notmatch '#EXT-X-ENDLIST') { $contractErrors.Add('R015.25: player não cria snapshot fechado da janela de reprodução') }
if ($libraryText -notmatch 'ResolvePlaylistPath' -or $libraryText -notmatch 'referenced') { $contractErrors.Add('R015.25: biblioteca ainda contabiliza mídia órfã fora do manifesto') }








# R015.26: impede contratos históricos de contradizerem hardenings mais novos.
# R015.27 permite ajuste conservador de buffer (ex.: 64M/128) desde que não haja regressão aos valores excessivos.
if ($selectorText -match '"-maxrate",\s*"3500k"') { $contractErrors.Add('R015.26: bitrate voltou a ser literal em vez de configurável') }








# R015.27: isolamento de epochs por sessão + watchdog baseado em atividade real do pipeline.
$storageLayoutText = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Storage\StorageLayout.cs') -Raw -Encoding UTF8
if ($storageLayoutText -notmatch 'GetSessionEpochDirectory' -or $storageLayoutText -notmatch 's_\{safeSession\}') { $contractErrors.Add('R015.27: epochs ainda podem colidir entre sessões do mesmo dia') }
if ($coordinatorText -notmatch 'EnsureSessionEpoch' -or $coordinatorText -notmatch 'GetSessionEpochDirectory') { $contractErrors.Add('R015.27: RecorderCoordinator não usa pasta de epoch isolada por sessão') }
if ($coordinatorText -notmatch 'GetLatestPipelineActivityUtc' -or $coordinatorText -notmatch 'TailRecentFfmpegError') { $contractErrors.Add('R015.27: watchdog/diagnóstico de pipeline incompletos') }
if ($coordinatorText -notmatch 'recoveryCause:\s*"stall"' -or $coordinatorText -notmatch 'recoveryCause:\s*"unexpected-exit"') { $contractErrors.Add('R015.27: causa de recovery não é diferenciada') }
























# R015.29/R015.32/R015.33: mantém fragments em keyframes independentes e reduz o GOP
# de navegação para 2 s sem reduzir a duração dos fragments HLS.
if ($captureText -notmatch '"-hls_flags",\s*"independent_segments\+temp_file\+program_date_time"') { $contractErrors.Add('R015.33: HLS não está alinhado a keyframes independentes') }
if ($captureText -match '"-hls_flags",\s*"[^"]*split_by_time') { $contractErrors.Add('R015.33: split_by_time voltou e pode cortar fragment fora de keyframe') }
# R016.13 preserva 2 s no modo clássico, mas no modo adaptativo usa AdaptiveKeyframeSeconds
# (padrão 10 s) para reduzir overhead sem quebrar a independência dos segmentos HLS.
if ($captureText -notmatch 'AdaptiveRecordingEnabled[\s\S]{0,220}AdaptiveKeyframeSeconds' -or
    $captureText -notmatch ':\s*Math\.Min\(2,\s*Math\.Max\(1,\s*r\.FragmentSeconds\)\)' -or
    $captureText -notmatch '"-force_key_frames",\s*\$"expr:gte\(t,n_forced\*\{keyframeSeconds\}\)"') {
  $contractErrors.Add('R016.13: política de keyframes clássico/adaptativo ou force_key_frames ausente')
}








# R015.30: pontos de busca AMF + proxy de playback indexado + informações na imagem.
$historyTextR01530 = Get-Content (Join-Path $Root 'CameraGuard.App\HistoryForm.cs') -Raw -Encoding UTF8
$programTextR01530 = Get-Content (Join-Path $Root 'CameraGuard.App\Program.cs') -Raw -Encoding UTF8
if ($selectorText -notmatch 'EncoderKind\.H264Amf[\s\S]{0,320}"-forced_idr",\s*"1"' -or $selectorText -notmatch 'EncoderKind\.H264Amf[\s\S]{0,360}"-bf",\s*"0"') { $contractErrors.Add('R015.30: H264 AMF sem IDR forçado/B-frames desabilitados para seek') }
if ($selectorText -notmatch 'EncoderKind\.HevcAmf[\s\S]{0,380}"-gops_per_idr",\s*"1"' -or $selectorText -notmatch 'EncoderKind\.HevcAmf[\s\S]{0,420}"-header_insertion_mode",\s*"idr"') { $contractErrors.Add('R015.30: HEVC AMF sem cadência explícita de IDR/header') }
if ($libraryText -notmatch 'CreateSeekablePlaybackProxyAsync' -or $libraryText -notmatch '"-c",\s*"copy"' -or $libraryText -notmatch '\.partial\.mp4') { $contractErrors.Add('R016.2: player não prepara proxy MP4 indexado por stream copy') }
if ($libraryText -notmatch 'CleanupOldPlaybackCache' -or $libraryText -match 'SchedulePlaybackCacheCleanup') { $contractErrors.Add('R015.30: cache de playback pode ser removido prematuramente ou não expira por idade') }
if ($captureText -notmatch 'BuildVideoFilters\(plan,\s*r\)' -or
    $captureText -notmatch 'if\s*\(settings\.TimestampOverlay\)' -or
    $captureText -notmatch '%\{localtime\}') {
  $contractErrors.Add('R016.13: overlay robusto de data/hora ausente ou fora do pipeline atual')
}
if ($captureText -match 'CAM \{cameraLabel\}') { $contractErrors.Add('R015.33: nome da câmera voltou ao overlay apesar de não ser necessário') }
# Overlay continua disponível na área avançada; o agrupador foi simplificado de
# 'Informações na imagem' para 'Sobreposição' na masterização visual.
if ($settingsViewTextR01525 -notmatch 'Data/hora na imagem' -or
    $settingsViewTextR01525 -notmatch 'AddSetting\(advanced,\s*"Sobreposição",\s*_timestamp\)') { $contractErrors.Add('R015.33: UI não explicita o overlay de data/hora') }
if ($historyTextR01530 -notmatch 'new\s+CameraGuardPlayerForm\(_library,\s*entry\)' -or $historyTextR01530 -notmatch 'CameraGuard Player') { $contractErrors.Add('R016.2: HistoryForm não abre o player próprio') }
# No modo de teste Drive, a biblioteca deve usar a raiz efetiva temporária; fora dele, effectiveStorageRoot coincide com settings.Storage.RootDirectory.
if ($programTextR01530 -notmatch 'new\s+RecordingLibraryService\(effectiveStorageRoot,\s*ffmpegPath,\s*settings\.Storage,\s*cloudArchive\.ArchiveRootDirectory\)') { $contractErrors.Add('R015.30+: RecordingLibraryService não recebe raiz efetiva + FFmpeg + StorageSettings + arquivo em nuvem') }








# R015.32: continuidade de playback, ownership do FFmpeg e UI compacta.
if ($runnerText -notmatch 'JobObjectLimitKillOnJobClose' -or $runnerText -notmatch 'AssignProcessToJobObject') { $contractErrors.Add('R015.32: FFmpeg principal não está vinculado a Job Object best-effort') }
if ($libraryText -notmatch 'LastPlaybackMode' -or $libraryText -notmatch '\+genpts\+discardcorrupt' -or $libraryText -notmatch 'max_interleave_delta') { $contractErrors.Add('R016.2: proxy de playback não preserva robustez de remux') }
if ($mainFormText -notmatch 'UiStyle\.ApplyForm\(this,\s*new Size\(560,\s*330\),\s*new Size\(520,\s*310\)\)' -or $mainFormText -notmatch 'Segoe UI Semibold' -or $mainFormText -notmatch 'UiStyle\.StyleButton\(button\)') { $contractErrors.Add('R015.32: tela principal não está no layout compacto/polido atual') }
if ($historyTextR01530 -notmatch '_playbackStatus' -or $historyTextR01530 -notmatch 'CameraGuard Player') { $contractErrors.Add('R016.2: tela Gravações não informa o player próprio') }








# R016.1: retenção local configurável + observabilidade de build no Drive.
if ($appSettingsText -notmatch 'RetentionMode' -or $appSettingsText -notmatch 'MaxLocalStorageGB') { $contractErrors.Add('R016.1: modelo de armazenamento não expõe modo/limite local') }
if ($retentionText -notmatch 'RunAsync\(StorageSettings settings' -or $retentionText -notmatch 'local-storage-cap' -or $retentionText -notmatch 'DeleteOldestDayAsync') { $contractErrors.Add('R016.1: retenção por espaço/dia não está integrada') }
if ($settingsViewTextR01525 -notmatch 'Modo de retenção' -or $settingsViewTextR01525 -notmatch 'Limite local(?: geral)? \(GB\)') { $contractErrors.Add('R016.1: UI não expõe retenção por espaço/dias') }
if ($coordinatorText -notmatch '_retention\.RunAsync\(_settings\.Storage,\s*ct\)') { $contractErrors.Add('R016.1: reserva de disco ainda usa retenção legada') }
if ($maintenanceText -notmatch '_retention\.RunAsync\(_settings\.Storage,\s*ct\)') { $contractErrors.Add('R016.1: manutenção ainda usa retenção legada') }
if ($prepareReleaseText -notmatch 'artifacts\\build-logs' -or $prepareReleaseText -notmatch 'latest-build\.log' -or $prepareReleaseText -notmatch 'latest-build\.json') { $contractErrors.Add('R016.1: build não persiste histórico/latest logs no Drive') }
















# R016.2: player próprio leve + timeline/thumbnail + backup diário em pasta sincronizada.
$playerPath = Join-Path $Root 'CameraGuard.App\CameraGuardPlayerForm.cs'
$backupPath = Join-Path $Root 'CameraGuard.Infrastructure\Storage\DailyBackupService.cs'
$appProjectText = Get-Content (Join-Path $Root 'CameraGuard.App\CameraGuard.App.csproj') -Raw -Encoding UTF8
if (-not (Test-Path $playerPath -PathType Leaf)) { $contractErrors.Add('R016.2: CameraGuardPlayerForm.cs ausente') }
if (-not (Test-Path $backupPath -PathType Leaf)) { $contractErrors.Add('R016.2: DailyBackupService.cs ausente') }
if (Test-Path $playerPath -PathType Leaf) {
  $playerText = Get-Content $playerPath -Raw -Encoding UTF8
  if ($playerText -notmatch 'MediaElement' -or $playerText -notmatch 'ElementHost' -or $playerText -notmatch 'TrackBar') { $contractErrors.Add('R016.2: player próprio não usa Media Foundation/WPF com timeline WinForms') }
  if ($playerText -notmatch 'ShowThumbnailAsync' -or $playerText -notmatch 'GetThumbnailAsync' -or $playerText -notmatch 'FormatWallClock') { $contractErrors.Add('R016.2: hover de thumbnail/timeline por horário incompleto') }
  if ($playerText -notmatch 'player\.seek' -or $playerText -notmatch 'player\.media\.failed') { $contractErrors.Add('R016.2: player não registra seek/falhas em log') }
}
if ($appProjectText -notmatch '<UseWPF>true</UseWPF>') { $contractErrors.Add('R016.2: projeto App não habilita WPF para MediaElement leve') }
if ($libraryText -notmatch 'PreparedPlayback' -or $libraryText -notmatch 'GetThumbnailAsync' -or $libraryText -notmatch '\.partial\.mp4' -or $libraryText -notmatch '\+faststart') { $contractErrors.Add('R016.2: biblioteca de playback não prepara MP4 seekable/thumbnail') }
if ($libraryText -notmatch '#EXT-X-PROGRAM-DATE-TIME' -or $libraryText -notmatch 'PlaybackTimelinePoint') { $contractErrors.Add('R016.2: timeline não preserva relógio real dos fragments') }
if ($appSettingsText -notmatch 'BackupEnabled' -or $appSettingsText -notmatch 'BackupDirectory' -or $appSettingsText -notmatch 'RequireBackupBeforeDelete') { $contractErrors.Add('R016.2: configurações de backup incompletas') }
if ($settingsViewTextR01525 -notmatch 'Criar backup diário em pasta sincronizada' -or $settingsViewTextR01525 -notmatch 'Pasta de backup' -or $settingsViewTextR01525 -notmatch 'Google Drive Desktop') { $contractErrors.Add('R016.2: UI de backup não está exposta') }
if (Test-Path $backupPath -PathType Leaf) {
  $backupText = Get-Content $backupPath -Raw -Encoding UTF8
  if ($backupText -notmatch 'ZipArchive' -or $backupText -notmatch 'CompressionLevel\.NoCompression' -or $backupText -notmatch '\.sha256' -or $backupText -notmatch '\.partial') { $contractErrors.Add('R016.2: pacote diário leve/atômico/checksum incompleto') }
  if ($backupText -notmatch 'CanDeleteDay' -or $backupText -notmatch 'RequireBackupBeforeDelete') { $contractErrors.Add('R016.2: retenção não pode depender da confirmação de backup') }
}
if ($retentionText -notmatch 'Func<string, bool>\?\s+_canDeleteDay' -or $retentionText -notmatch 'CanDeleteDay\(candidate\.DayKey\)') { $contractErrors.Add('R016.2: retenção pode apagar dia antes do backup') }
if ($maintenanceText -notmatch '_backup\.RunOnceAsync' -or $maintenanceText -notmatch '_retention\.RunAsync') { $contractErrors.Add('R016.2: manutenção não executa backup antes da retenção') }
if ($programTextR01530 -notmatch 'new DailyBackupService' -or $programTextR01530 -notmatch 'backup\.CanDeleteDay') { $contractErrors.Add('R016.2: composition root não integra backup/retenção') }
if ($settingsStoreText -notmatch 'settings\.ConfigVersion\s*<\s*16' -or
    $settingsStoreText -notmatch 'settings\.Recording\.Fps\s*=\s*25') {
  $contractErrors.Add('R016.2: migração para v16 não preserva o perfil Equilibrado de 25 fps das instalações antigas')
}
















# R016.3/R016.4: saúde passiva por módulo + captura de falhas não tratadas.
$moduleHealthPath = Join-Path $Root 'CameraGuard.App\Diagnostics\ModuleHealthService.cs'
$runtimeFaultPath = Join-Path $Root 'CameraGuard.App\Diagnostics\RuntimeFaultMonitor.cs'
$diagnosticsServicePath = Join-Path $Root 'CameraGuard.App\Diagnostics\DiagnosticsService.cs'
$supportBundlePath = Join-Path $Root 'CameraGuard.Infrastructure\Diagnostics\SupportBundleService.cs'
if (-not (Test-Path $moduleHealthPath -PathType Leaf)) { $contractErrors.Add('R016.3: ModuleHealthService.cs ausente') }
if (-not (Test-Path $runtimeFaultPath -PathType Leaf)) { $contractErrors.Add('R016.4: RuntimeFaultMonitor.cs ausente') }
if (Test-Path $moduleHealthPath -PathType Leaf) {
  $moduleHealthText = Get-Content $moduleHealthPath -Raw -Encoding UTF8
  if ($moduleHealthText -notmatch 'module-health-latest\.json' -or $moduleHealthText -notmatch 'TimeSpan\.FromHours\(1\)' -or $moduleHealthText -notmatch 'module\.health\.completed') { $contractErrors.Add('R016.3: saúde passiva por módulo incompleta') }
  if ($moduleHealthText -notmatch 'BackupDirectory' -or $moduleHealthText -notmatch 'CameraGuard.*Diagnostics') { $contractErrors.Add('R016.3: module health não possui espelho de diagnóstico para backup') }
}
if ($programTextR01530 -notmatch 'new\s+ModuleHealthService\s*\(' -or
    $programTextR01530 -notmatch 'moduleHealth\.Start\([^)]*initialDelay:\s*TimeSpan\.FromMinutes\(2\)[^)]*\)' -or
    $programTextR01530 -notmatch 'DisposeAsyncBounded\(moduleHealth') {
  $contractErrors.Add('R016.3: ModuleHealthService não está integrado ao lifecycle do app com startup atrasado + shutdown bounded')
}
if (Test-Path $runtimeFaultPath -PathType Leaf) {
  $runtimeFaultText = Get-Content $runtimeFaultPath -Raw -Encoding UTF8
  if ($runtimeFaultText -notmatch 'Application\.ThreadException' -or $runtimeFaultText -notmatch 'AppDomain\.CurrentDomain\.UnhandledException' -or $runtimeFaultText -notmatch 'TaskScheduler\.UnobservedTaskException') { $contractErrors.Add('R016.4: captura global de falhas incompleta') }
  if ($runtimeFaultText -notmatch 'runtime-faults\.jsonl' -or $runtimeFaultText -notmatch 'REDACTED_PROFILE' -or $runtimeFaultText -notmatch 'BackupDirectory') { $contractErrors.Add('R016.4: log global não é persistente/sanitizado/espelhável') }
}
# Logs de falha seguem runtimeArtifactsRoot para ficarem no Drive durante os ensaios e locais na versão consolidada.
if ($programTextR01530 -notmatch 'new\s+RuntimeFaultMonitor\(runtimeArtifactsRoot,\s*settings\.Storage\)' -or $programTextR01530 -notmatch 'runtimeFaults\.Start\(\)') { $contractErrors.Add('R016.4: RuntimeFaultMonitor não é instalado no startup/raiz efetiva de artefatos') }
$diagnosticsServiceText = Get-Content $diagnosticsServicePath -Raw -Encoding UTF8
if ($diagnosticsServiceText -notmatch 'Modo retenção' -or $diagnosticsServiceText -notmatch 'Backup diário' -or $diagnosticsServiceText -notmatch 'module-health-latest\.json') { $contractErrors.Add('R016.4: snapshot de diagnóstico não resume armazenamento/backup/module health') }
$supportBundleText = Get-Content $supportBundlePath -Raw -Encoding UTF8
if ($supportBundleText -notmatch '"\*\.log"' -or $supportBundleText -notmatch 'BackupDirectoryConfigured' -or $supportBundleText -notmatch 'MaxLocalStorageGB') { $contractErrors.Add('R016.4: bundle de suporte não inclui player/shutdown logs ou resumo de armazenamento') }
if ($prepareReleaseText -notmatch 'failedStage' -or $prepareReleaseText -notmatch 'failedModule' -or $prepareReleaseText -notmatch 'runtimeFaults') { $contractErrors.Add('R016.4: latest-build.json não aponta módulo/estágio/log global') }
















# R016.5: framework transacional de migrations do catálogo antes de qualquer schema incompatível.
$migrationServicePath = Join-Path $Root 'CameraGuard.Infrastructure\Catalog\CatalogMigrationService.cs'
$schemaBootstrapPath = Join-Path $Root 'CameraGuard.App\schema_R008.sql'
if (-not (Test-Path $migrationServicePath -PathType Leaf)) { $contractErrors.Add('R016.5: CatalogMigrationService.cs ausente') }
if (Test-Path $migrationServicePath -PathType Leaf) {
  $migrationText = Get-Content $migrationServicePath -Raw -Encoding UTF8
  if ($migrationText -notmatch 'BeginTransactionAsync' -or $migrationText -notmatch 'catalog-before-v' -or $migrationText -notmatch 'PRAGMA quick_check') { $contractErrors.Add('R016.5: migration sem transação/backup/quick_check') }
  if ($migrationText -notmatch 'SupportedSchemaVersion\s*=\s*8' -or $migrationText -notmatch 'initialVersion\s*>\s*CatalogMigrations\.SupportedSchemaVersion') { $contractErrors.Add('R016.5: proteção contra downgrade/schema futuro ausente') }
  if ($migrationText -notmatch 'catalog-migration-latest\.json' -or $migrationText -notmatch 'catalog\.migration\.failed') { $contractErrors.Add('R016.5: observabilidade de migration incompleta') }
}
$schemaBootstrapText = Get-Content $schemaBootstrapPath -Raw -Encoding UTF8
if ($schemaBootstrapText -match 'INSERT\s+OR\s+REPLACE\s+INTO\s+app_meta\(key,value\).*schema_version') { $contractErrors.Add('R016.5: bootstrap ainda pode rebaixar schema_version a cada startup') }
if ($schemaBootstrapText -notmatch 'INSERT\s+OR\s+IGNORE\s+INTO\s+app_meta\(key,value\).*schema_version') { $contractErrors.Add('R016.5: bootstrap não preserva schema_version existente') }
if ($programTextR01530 -notmatch 'new\s+CatalogMigrationService\s*\(' -or $programTextR01530 -notmatch 'catalogMigrations\.ApplyPendingAsync\(\)') { $contractErrors.Add('R016.5: migration service não está no startup antes da gravação') }
if ($moduleHealthText -notmatch 'catalog-migration' -or $moduleHealthText -notmatch 'catalog-migration-latest\.json') { $contractErrors.Add('R016.5: module health não observa o estado das migrations') }
if ($prepareReleaseText -notmatch 'catalogMigration') { $contractErrors.Add('R016.5: latest-build.json não aponta o relatório de migration') }
















# R016.6: BootRecovery granular por epoch. Uma epoch corrompida não pode abortar as demais.
$bootRecoveryPath = Join-Path $Root 'CameraGuard.Recording\Recovery\BootRecoveryService.cs'
if (-not (Test-Path $bootRecoveryPath -PathType Leaf)) { $contractErrors.Add('R016.6: BootRecoveryService.cs ausente') }
if (Test-Path $bootRecoveryPath -PathType Leaf) {
  $bootRecoveryText = Get-Content $bootRecoveryPath -Raw -Encoding UTF8
  if ($bootRecoveryText -notmatch 'boot\.recovery\.epoch\.failed' -or $bootRecoveryText -notmatch 'boot\.recovery\.session\.deferred') { $contractErrors.Add('R016.6: falha por epoch/sessão não possui observabilidade estruturada') }
  if ($bootRecoveryText -notmatch 'sessionHasPendingEpoch' -or $bootRecoveryText -notmatch 'failedEpochs') { $contractErrors.Add('R016.6: recovery não rastreia pendências por epoch') }
  if ($bootRecoveryText -notmatch 'outras epochs continuarão' -or $bootRecoveryText -notmatch 'próximo boot') { $contractErrors.Add('R016.6: contrato de continuidade/retry por epoch ausente') }
  if ($bootRecoveryText -notmatch 'boot\.recovery\.manifest\.failed' -or $bootRecoveryText -notmatch 'foreach \(var day in daysNeedingRebuild\)') { $contractErrors.Add('R016.6: rebuild de manifesto ainda pode interromper os demais dias') }
  if ($bootRecoveryText -notmatch 'SessionsDeferred' -or $bootRecoveryText -notmatch 'EpochFailures' -or $bootRecoveryText -notmatch 'ManifestFailures') { $contractErrors.Add('R016.6: resultado de boot recovery não expõe falhas parciais') }
}








# R016.8: identidade de dispositivos DirectShow homônimos sem Alternative name.
$deviceDiscoveryPathR0168 = Join-Path $Root 'CameraGuard.Recording\Devices\FfmpegDeviceDiscovery.cs'
$deviceSelectionPathR0168 = Join-Path $Root 'CameraGuard.Recording\Devices\DeviceSelectionService.cs'
$deviceContinuityPathR0168 = Join-Path $Root 'CameraGuard.Recording\Devices\DeviceContinuityPlanner.cs'
$captureCommandPathR0168 = Join-Path $Root 'CameraGuard.Recording\FFmpeg\FfmpegCaptureCommandBuilder.cs'
$capabilityProbePathR0168 = Join-Path $Root 'CameraGuard.Recording\FFmpeg\DeviceCapabilitiesProbe.cs'
$settingsViewPathR0168 = Join-Path $Root 'CameraGuard.App\SettingsView.cs'
$deviceDiscoveryTextR0168 = Get-Content $deviceDiscoveryPathR0168 -Raw -Encoding UTF8
$deviceSelectionTextR0168 = Get-Content $deviceSelectionPathR0168 -Raw -Encoding UTF8
$deviceContinuityTextR0168 = Get-Content $deviceContinuityPathR0168 -Raw -Encoding UTF8
$captureCommandTextR0168 = Get-Content $captureCommandPathR0168 -Raw -Encoding UTF8
$capabilityProbeTextR0168 = Get-Content $capabilityProbePathR0168 -Raw -Encoding UTF8
$settingsViewTextR0168 = Get-Content $settingsViewPathR0168 -Raw -Encoding UTF8
if ($deviceDiscoveryTextR0168 -notmatch 'int DeviceNumber = 0' -or $deviceDiscoveryTextR0168 -notmatch '\|dup=') { $contractErrors.Add('R016.8: discovery não preserva homônimos por número') }
if ($captureCommandTextR0168 -notmatch '-video_device_number' -or $captureCommandTextR0168 -notmatch '-audio_device_number') { $contractErrors.Add('R016.8: comando de captura não seleciona occurrence DirectShow') }
if ($capabilityProbeTextR0168 -notmatch '-video_device_number' -or $capabilityProbeTextR0168 -notmatch 'camera\.DeviceNumber') { $contractErrors.Add('R016.8: capability probe não aponta occurrence correta') }
if ($deviceSelectionTextR0168 -notmatch 'byUniqueName' -or $deviceSelectionTextR0168 -notmatch '\|dup=') { $contractErrors.Add('R016.8: fallback por nome ainda é ambíguo') }
if ($deviceContinuityTextR0168 -match 'FriendlyName, current\.FriendlyName') { $contractErrors.Add('R016.8: continuity ainda conflaciona dispositivos homônimos') }
if ($settingsViewTextR0168 -notmatch 'nameCounts' -or $settingsViewTextR0168 -notmatch 'displayOrdinals' -or $settingsViewTextR0168 -notmatch 'dispositivo \{displayOrdinals\[device\.Id\]\}') { $contractErrors.Add('R016.8: UI não diferencia nomes duplicados') }








# R016.7: migração transacional da pasta base antes de reabilitar edição do storage root.
$storageMigrationPath = Join-Path $Root 'CameraGuard.Infrastructure\Storage\StorageRootMigrationService.cs'
$settingsViewPathR0167 = Join-Path $Root 'CameraGuard.App\SettingsView.cs'
if (-not (Test-Path $storageMigrationPath -PathType Leaf)) { $contractErrors.Add('R016.7: StorageRootMigrationService.cs ausente') }
if (Test-Path $storageMigrationPath -PathType Leaf) {
  $storageMigrationText = Get-Content $storageMigrationPath -Raw -Encoding UTF8
  if ($storageMigrationText -notmatch 'storage-root-migration-request\.json' -or $storageMigrationText -notmatch 'storage-root-migration-latest\.json') { $contractErrors.Add('R016.7: request/report da migração de storage ausentes') }
  if ($storageMigrationText -notmatch 'BackupDatabase' -or $storageMigrationText -notmatch 'catalog-before-storage-root-') { $contractErrors.Add('R016.7: backup consistente do catálogo ausente') }
  if ($storageMigrationText -notmatch 'CopyTreeVerifiedAsync' -or $storageMigrationText -notmatch 'copied\.Length\s*!=\s*file\.Length') { $contractErrors.Add('R016.7: cópia/verificação da mídia incompleta') }
  if ($storageMigrationText -notmatch 'Directory\.Move\(stageRecordings,\s*destinationRecordings\)' -or $storageMigrationText -notmatch 'settings\.Storage\.RootDirectory\s*=\s*targetRoot') { $contractErrors.Add('R016.7: promoção/commit da nova raiz ausente') }
  if ($storageMigrationText -notmatch 'settings\.Storage\.RootDirectory\s*=\s*sourceRoot' -or $storageMigrationText -notmatch 'TryDeleteDirectory\(destinationRecordings\)') { $contractErrors.Add('R016.7: rollback pré-commit incompleto') }
  if ($storageMigrationText -notmatch 'FileAttributes\.ReparsePoint' -or $storageMigrationText -notmatch 'ValidateRootPair') { $contractErrors.Add('R016.7: proteção contra links/raízes aninhadas ausente') }
  if ($storageMigrationText -notmatch 'storage\.root\.migration\.requested' -or $storageMigrationText -notmatch 'storage\.root\.migration\.completed' -or $storageMigrationText -notmatch 'storage\.root\.migration\.failed') { $contractErrors.Add('R016.7: observabilidade da migração incompleta') }
}
$settingsViewTextR0167 = Get-Content $settingsViewPathR0167 -Raw -Encoding UTF8
if ($settingsViewTextR0167 -notmatch '_rootBrowse\s*=\s*new\(\)\s*\{\s*Text\s*=\s*"Escolher\.\.\."' -or
    $settingsViewTextR0167 -notmatch 'QueueAsync\(currentRootFull,\s*requestedRootFull\)') {
  $contractErrors.Add('R016.7: UI não agenda a migração da pasta base')
}
$processPendingPos = $programTextR01530.IndexOf('storageRootMigration.ProcessPendingAsync')
$storageLayoutPos = $programTextR01530.IndexOf('new StorageLayout')
if ($processPendingPos -lt 0 -or $storageLayoutPos -lt 0 -or $processPendingPos -ge $storageLayoutPos) { $contractErrors.Add('R016.7: migração da raiz não ocorre antes da composição de StorageLayout') }
if ($moduleHealthText -notmatch 'storage-root-migration' -or $moduleHealthText -notmatch 'storage-root-migration-latest\.json') { $contractErrors.Add('R016.7: module health não observa a migração da raiz') }
if ($prepareReleaseText -notmatch 'storageRootMigration') { $contractErrors.Add('R016.7: latest-build.json não aponta relatório da migração da raiz') }








# R016.9/final: updater simples por GitHub Releases API + digest SHA-256 do asset.
$updateServicePath = Join-Path $Root 'CameraGuard.Infrastructure\Updates\UpdateChannelService.cs'
$githubReleasePath = Join-Path $Root '04_PREPARAR_RELEASE_GITHUB.cmd'
if (-not (Test-Path $updateServicePath -PathType Leaf)) { $contractErrors.Add('R016.9: UpdateChannelService.cs ausente') }
if (-not (Test-Path $githubReleasePath -PathType Leaf)) { $contractErrors.Add('R016.9/final: 04_PREPARAR_RELEASE_GITHUB.cmd ausente') }
if (Test-Path $updateServicePath -PathType Leaf) {
  $updateServiceText = Get-Content $updateServicePath -Raw -Encoding UTF8
  if ($updateServiceText -notmatch 'api\.github\.com/repos/Hailton-Reis/CameraGuard/releases/latest' -or $updateServiceText -notmatch 'GitHub Releases') { $contractErrors.Add('R016.9/final: updater não consulta diretamente a última GitHub Release oficial') }
  if ($updateServiceText -match 'RSA-SHA256-PKCS1|EmbeddedPublicKeyPem|stable\.json|CAMERAGUARD_UPDATE_PRIVATE_KEY_PATH') { $contractErrors.Add('R016.9/final: updater ainda contém dependência do canal RSA/stable.json antigo') }
  if ($updateServiceText -notmatch 'JsonPropertyName\("digest"\)' -or $updateServiceText -notmatch 'sha256:' -or $updateServiceText -notmatch 'PackageSha256') { $contractErrors.Add('R016.9/final: digest SHA-256 do asset GitHub não está protegido') }
  if ($updateServiceText -notmatch 'github\.com' -or $updateServiceText -notmatch '/releases/download/' -or $updateServiceText -notmatch 'UriSchemeHttps' -or $updateServiceText -notmatch 'credenciais embutidas') { $contractErrors.Add('R016.9: URL do Setup não está restrita a HTTPS/GitHub Releases') }
  if ($updateServiceText -notmatch 'IncrementalHash\.CreateHash\(HashAlgorithmName\.SHA256\)' -or $updateServiceText -notmatch 'PackageBytes' -or $updateServiceText -notmatch '\.partial') { $contractErrors.Add('R016.9: staging não valida tamanho/SHA-256 de forma atômica') }
  if ($updateServiceText -notmatch 'retain-previous-package' -or $updateServiceText -notmatch 'MaxCachedPackages' -or $updateServiceText -notmatch 'PrunePackageCache') { $contractErrors.Add('R016.9: política de rollback/cache ausente') }
  if ($updateServiceText -notmatch 'AutomaticInstallationEnabled\s*=\s*true' -or $updateServiceText -notmatch 'PrepareInstallationAsync' -or $updateServiceText -notmatch 'BuildInstallerHelperScript' -or $updateServiceText -notmatch '/VERYSILENT') { $contractErrors.Add('R016.9/final: aplicação segura do Setup após encerramento não está protegida') }
  if ($updateServiceText -notmatch 'update-channel-latest\.json' -or $updateServiceText -notmatch 'staged-update\.json' -or $updateServiceText -notmatch 'update\.github\.package\.staged' -or $updateServiceText -notmatch 'update\.github\.install\.prepared') { $contractErrors.Add('R016.9/final: observabilidade do updater GitHub incompleta') }
}
if (Test-Path $githubReleasePath -PathType Leaf) {
  $githubReleaseText = Get-Content $githubReleasePath -Raw -Encoding UTF8
  if ($githubReleaseText -notmatch 'Hailton-Reis/CameraGuard' -or $githubReleaseText -notmatch 'CameraGuard-Setup-%VERSION%-win-x64\.exe' -or $githubReleaseText -notmatch 'Get-FileHash' -or $githubReleaseText -notmatch 'PASS_READY_TO_PUBLISH') { $contractErrors.Add('R016.9/final: comando de release GitHub não valida o Setup atual') }
  if ($githubReleaseText -match 'CAMERAGUARD_UPDATE_PRIVATE_KEY_PATH|prepare-update-channel\.ps1|artifacts\\update-channel\\stable\.json|updates\\stable\.json|required=yes') { $contractErrors.Add('R016.9/final: comando de release ainda depende da infraestrutura de chave/stable.json antiga') }
}
if ($programTextR01530 -notmatch 'new\s+UpdateChannelService\s*\(' -or $programTextR01530 -notmatch 'support,\s*updates') { $contractErrors.Add('R016.9: UpdateChannelService não está integrado ao composition root/UI') }
if ($mainFormText -notmatch 'Baixar atualização' -or $mainFormText -notmatch 'Instalar atualização' -or $mainFormText -notmatch '_updates\.CheckAsync' -or $mainFormText -notmatch '_updates\.StageAsync' -or $mainFormText -notmatch '_updates\.PrepareInstallationAsync' -or $mainFormText -notmatch 'GitHub Releases' -or $mainFormText -notmatch 'Application\.Exit\(\)') { $contractErrors.Add('R016.9/final: UI não oferece check/download/aplicação explícitos via GitHub') }
if ($moduleHealthText -notmatch 'update-channel' -or $moduleHealthText -notmatch 'DefaultGitHubReleaseApi' -or $moduleHealthText -notmatch 'api\.github\.com') { $contractErrors.Add('R016.9/final: module health não observa a GitHub Releases API') }
if ($supportBundleText -notmatch 'Path\.Combine\(_appData,\s*"updates"\)' -or $supportBundleText -notmatch '"updates",\s*"\*\.json"') { $contractErrors.Add('R016.9: bundle de suporte não inclui metadados do updater') }
if ($prepareReleaseText -notmatch 'updateChannel' -or $prepareReleaseText -notmatch 'stagedUpdate') { $contractErrors.Add('R016.9: latest-build.json não aponta diagnósticos do updater') }

















# R016.10: Authenticode opcional para builds internos e obrigatório sob política de release pública.
$codeSignScriptPath = Join-Path $Root 'scripts\sign-artifacts.ps1'
$publishWindowsPath = Join-Path $Root 'scripts\publish-windows.ps1'
$verifyReleasePath = Join-Path $Root 'scripts\verify-release.ps1'
$buildInstallerPath = Join-Path $Root 'scripts\build-installer.ps1'
$installerIssPath = Join-Path $Root 'installer\CameraGuard.iss'
$installerCmdPath = Join-Path $Root '02_GERAR_INSTALADOR.cmd'
if (-not (Test-Path $codeSignScriptPath -PathType Leaf)) { $contractErrors.Add('R016.10: sign-artifacts.ps1 ausente') }
if (Test-Path $codeSignScriptPath -PathType Leaf) {
  $codeSignText = Get-Content $codeSignScriptPath -Raw -Encoding UTF8
  if ($codeSignText -notmatch 'signtool\.exe' -or $codeSignText -notmatch "'/fd'.*'SHA256'" -or $codeSignText -notmatch "'/tr'" -or $codeSignText -notmatch "'/td'.*'SHA256'") { $contractErrors.Add('R016.10: Authenticode não usa SignTool + SHA-256 + timestamp RFC3161') }
  if ($codeSignText -notmatch 'Get-AuthenticodeSignature' -or $codeSignText -notmatch 'SignatureStatus\]::Valid') { $contractErrors.Add('R016.10: assinatura não é verificada após o signing') }
  if ($codeSignText -notmatch 'CAMERAGUARD_CODESIGN_CERT_THUMBPRINT' -or $codeSignText -notmatch 'CAMERAGUARD_CODESIGN_PFX_PATH' -or $codeSignText -notmatch 'CAMERAGUARD_CODESIGN_TIMESTAMP_URL') { $contractErrors.Add('R016.10: configuração externa do certificado/timestamp incompleta') }
  if ($codeSignText -notmatch 'codesign-report\.json' -or $codeSignText -notmatch "'SKIPPED'" -or $codeSignText -notmatch "'SIGNED'") { $contractErrors.Add('R016.10: observabilidade SIGNED/SKIPPED do code signing ausente') }
  if ($codeSignText -match '(?i)(BEGIN PRIVATE KEY|BEGIN RSA PRIVATE KEY)') { $contractErrors.Add('R016.10: material de chave privada não pode existir no script') }
}
if (Test-Path $publishWindowsPath -PathType Leaf) {
  $publishWindowsText = Get-Content $publishWindowsPath -Raw -Encoding UTF8
  $signIndex = $publishWindowsText.IndexOf('sign-artifacts.ps1')
  $verifyIndex = $publishWindowsText.IndexOf('verify-release.ps1')
  if ($signIndex -lt 0 -or $verifyIndex -lt 0 -or $signIndex -gt $verifyIndex) { $contractErrors.Add('R016.10: CameraGuard.exe deve ser assinado antes de gerar/verificar release-manifest') }
  if ($publishWindowsText -notmatch 'CAMERAGUARD_REQUIRE_CODESIGN' -or $publishWindowsText -notmatch 'codesign-report\.json') { $contractErrors.Add('R016.10: publish não suporta política required + relatório Authenticode') }
}
if (Test-Path $verifyReleasePath -PathType Leaf) {
  $verifyReleaseText = Get-Content $verifyReleasePath -Raw -Encoding UTF8
  if ($verifyReleaseText -notmatch 'codesign-report\.json' -or $verifyReleaseText -notmatch 'CAMERAGUARD_REQUIRE_CODESIGN' -or $verifyReleaseText -notmatch 'Get-AuthenticodeSignature') { $contractErrors.Add('R016.10: verify-release não valida coerência Authenticode') }
}
if (Test-Path $buildInstallerPath -PathType Leaf) {
  $buildInstallerText = Get-Content $buildInstallerPath -Raw -Encoding UTF8
  $isccIndex = $buildInstallerText.IndexOf('& $compiler')
  $installerSignIndex = $buildInstallerText.IndexOf('sign-artifacts.ps1')
  if ($isccIndex -lt 0 -or $installerSignIndex -lt 0 -or $installerSignIndex -lt $isccIndex) { $contractErrors.Add('R016.10: Setup.exe deve ser assinado somente depois de compilado pelo Inno Setup') }
  if ($buildInstallerText -notmatch 'codesign-installer-report\.json' -or $buildInstallerText -notmatch 'installer-release\.json' -or $buildInstallerText -notmatch 'Get-FileHash.*SHA256') { $contractErrors.Add('R016.10: instalador sem relatório de assinatura/hash final') }
  if ($buildInstallerText -notmatch 'Install-InnoSetupIfMissing' -or $buildInstallerText -notmatch 'JRSoftware\.InnoSetup' -or $buildInstallerText -notmatch 'winget\.exe') { $contractErrors.Add('R016.13/release: gerador do instalador não instala Inno Setup automaticamente quando ausente') }
}
if (Test-Path $installerIssPath -PathType Leaf) {
  $installerIssText = Get-Content $installerIssPath -Raw -Encoding UTF8
  if ($installerIssText -notmatch 'MyAppVersion "0\.16\.0"' -or $installerIssText -notmatch 'CameraGuard R016') { $contractErrors.Add('R016.10: definição do instalador ainda aponta para geração antiga') }
}
if (Test-Path $installerCmdPath -PathType Leaf) {
  $installerCmdText = Get-Content $installerCmdPath -Raw -Encoding UTF8
  if ($installerCmdText -notmatch 'Version "0\.16\.0"' -or $installerCmdText -notmatch 'codesign-installer-report\.json') { $contractErrors.Add('R016.10: launcher do instalador não aponta para v0.16.0/relatório de assinatura') }
  if ($installerCmdText -notmatch '-InstallMissingTools') { $contractErrors.Add('R016.13/release: launcher do instalador não habilita resolução automática de dependências') }
}
if ($moduleHealthText -notmatch 'code-signing' -or $moduleHealthText -notmatch 'codesign-report\.json') { $contractErrors.Add('R016.10: module health não observa estado do Authenticode') }
if ($supportBundleText -notmatch 'codesign-report\.json') { $contractErrors.Add('R016.10: bundle de suporte não inclui relatório de code signing') }
if ($prepareReleaseText -notmatch 'codeSigningRequired' -or $prepareReleaseText -notmatch 'codeSigningReport') { $contractErrors.Add('R016.10: latest-build.json não aponta política/relatório de code signing') }
























# R016.11: política oficial de instalação per-user e upgrades sem encerramento forçado.
$installerIssTextR01611 = Get-Content $installerIssPath -Raw -Encoding UTF8
$buildInstallerTextR01611 = Get-Content $buildInstallerPath -Raw -Encoding UTF8
if ($installerIssTextR01611 -notmatch '(?mi)^\s*DefaultDirName=\{localappdata\}\\Programs\\CameraGuard\s*$' -or
    $installerIssTextR01611 -notmatch '(?mi)^\s*PrivilegesRequired=lowest\s*$') {
  $contractErrors.Add('R016.11: instalador deixou de ser per-user/sem admin')
}
if ($installerIssTextR01611 -notmatch '(?mi)^\s*AppMutex=Local\\CameraGuard\.SingleInstance\s*$' -or
    $installerIssTextR01611 -notmatch '(?mi)^\s*CloseApplications=no\s*$') {
  $contractErrors.Add('R016.11: upgrade pode substituir binários com o CameraGuard ainda aberto')
}
if ($installerIssTextR01611 -notmatch '(?mi)^\s*SetupLogging=yes\s*$' -or
    $installerIssTextR01611 -notmatch '(?mi)^\s*UsePreviousAppDir=yes\s*$') {
  $contractErrors.Add('R016.11: logging/reuso seguro do diretório de upgrade ausente')
}
if ($buildInstallerTextR01611 -notmatch 'installerPolicyChecks' -or
    $buildInstallerTextR01611 -notmatch 'installer-policy\.json' -or
    $buildInstallerTextR01611 -notmatch "installScope\s*=\s*'per-user'" -or
    $buildInstallerTextR01611 -notmatch 'uninstallPreservesUserData\s*=\s*\$true') {
  $contractErrors.Add('R016.11: build do instalador não impõe/relata a política per-user')
}








# R016.12: agregador de evidências para o teste físico único.
$integratedScriptPath = Join-Path $Root 'scripts\integrated-validation-report.ps1'
$integratedCmdPath = Join-Path $Root '03_RESUMIR_TESTE_INTEGRADO.cmd'
if (-not (Test-Path $integratedScriptPath -PathType Leaf)) { $contractErrors.Add('R016.12: integrated-validation-report.ps1 ausente') }
if (-not (Test-Path $integratedCmdPath -PathType Leaf)) { $contractErrors.Add('R016.12: 03_RESUMIR_TESTE_INTEGRADO.cmd ausente') }
if (Test-Path $integratedScriptPath -PathType Leaf) {
  $integratedText = Get-Content $integratedScriptPath -Raw -Encoding UTF8
  if ($integratedText -notmatch 'latest-build\.json' -or $integratedText -notmatch 'module-health-latest\.json' -or $integratedText -notmatch 'runtime-faults\.jsonl' -or $integratedText -notmatch 'player\.log') { $contractErrors.Add('R016.12: agregador não cobre evidências principais') }
  if ($integratedText -notmatch 'latest-integrated-validation\.json' -or $integratedText -notmatch 'latest-integrated-validation\.md') { $contractErrors.Add('R016.12: agregador não persiste latest JSON/MD') }
  if ($integratedText -notmatch 'manualChecks' -or $integratedText -notmatch 'não substitui observação física') { $contractErrors.Add('R016.12: agregador não separa evidência automática de confirmação física') }
}








# R016.13: gravação adaptativa, rate-control orientado a qualidade, baixo consumo e cache bounded.
$appSettingsR01613 = Get-Content (Join-Path $Root 'CameraGuard.Core\Configuration\AppSettings.cs') -Raw -Encoding UTF8
$settingsStoreR01613 = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Configuration\SettingsStore.cs') -Raw -Encoding UTF8
$captureR01613 = Get-Content (Join-Path $Root 'CameraGuard.Recording\FFmpeg\FfmpegCaptureCommandBuilder.cs') -Raw -Encoding UTF8
$encoderR01613 = Get-Content (Join-Path $Root 'CameraGuard.Recording\FFmpeg\EncoderSelector.cs') -Raw -Encoding UTF8
$libraryR01613 = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Storage\RecordingLibraryService.cs') -Raw -Encoding UTF8
$settingsViewR01613 = Get-Content (Join-Path $Root 'CameraGuard.App\SettingsView.cs') -Raw -Encoding UTF8
$preflightR01613 = Get-Content (Join-Path $Root 'CameraGuard.App\Diagnostics\PreflightService.cs') -Raw -Encoding UTF8
$mainFormR01613 = Get-Content (Join-Path $Root 'CameraGuard.App\MainForm.cs') -Raw -Encoding UTF8
$programR01613 = Get-Content (Join-Path $Root 'CameraGuard.App\Program.cs') -Raw -Encoding UTF8
$appProjectR01613 = Get-Content (Join-Path $Root 'CameraGuard.App\CameraGuard.App.csproj') -Raw -Encoding UTF8
$maintenanceR01613 = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Maintenance\MaintenanceService.cs') -Raw -Encoding UTF8
$retentionR01613 = Get-Content (Join-Path $Root 'CameraGuard.Infrastructure\Storage\RetentionService.cs') -Raw -Encoding UTF8
$bootstrapR01613 = Get-Content (Join-Path $Root 'scripts\bootstrap-build-windows.ps1') -Raw -Encoding UTF8
$publishR01613 = Get-Content (Join-Path $Root 'scripts\publish-windows.ps1') -Raw -Encoding UTF8


if ($appSettingsR01613 -notmatch 'ConfigVersion\s*\{\s*get;\s*set;\s*\}\s*=\s*18' -or
    $appSettingsR01613 -notmatch 'AdaptiveRecordingEnabled' -or
    $appSettingsR01613 -notmatch 'AdaptiveMinFps' -or
    $appSettingsR01613 -notmatch 'AdaptiveMotionProfile' -or
    $appSettingsR01613 -notmatch 'AdaptiveKeyframeSeconds' -or
    $appSettingsR01613 -notmatch 'LowMemoryMode') {
  $contractErrors.Add('R016.13: configuração adaptativa v17 incompleta')
}
if ($settingsStoreR01613 -notmatch 'ConfigVersion\s*<\s*17' -or
    $settingsStoreR01613 -notmatch 'AdaptiveRecordingEnabled\s*=\s*false') {
  $contractErrors.Add('R016.13: migração v16->v17 não preserva comportamento estável existente')
}

$cloudArchivePathR01613 = Join-Path $Root 'CameraGuard.Infrastructure\Storage\CloudArchiveService.cs'
if (-not (Test-Path $cloudArchivePathR01613 -PathType Leaf)) {
  $contractErrors.Add('R016.13/cloud: CloudArchiveService.cs ausente')
} else {
  $cloudArchiveTextR01613 = Get-Content $cloudArchivePathR01613 -Raw -Encoding UTF8
  if ($cloudArchiveTextR01613 -notmatch 'class\s+CloudArchiveService\s*:\s*IAsyncDisposable' -or
      $cloudArchiveTextR01613 -notmatch 'CopyVerifiedAsync' -or
      $cloudArchiveTextR01613 -notmatch 'SHA256\.Create\(\)' -or
      $cloudArchiveTextR01613 -notmatch '\.cameraguard-uploading' -or
      $cloudArchiveTextR01613 -notmatch 'CanDeleteDay' -or
      $cloudArchiveTextR01613 -notmatch '!_settings\.RemoveLocalAfterArchive' -or
      $cloudArchiveTextR01613 -notmatch 'catch\s*\(IOException(?:\s+\w+)?\)' -or
      $cloudArchiveTextR01613 -notmatch 'MaxFilesPerPass\s*=\s*24' -or
      $cloudArchiveTextR01613 -notmatch 'MaxBytesPerPass\s*=\s*64L\s*\*\s*1024L\s*\*\s*1024L' -or
      $cloudArchiveTextR01613 -notmatch 'InventoryInterval\s*=\s*TimeSpan\.FromMinutes\(1\)' -or
      $cloudArchiveTextR01613 -notmatch 'MediaStableAge\s*=\s*TimeSpan\.FromSeconds\(12\)' -or
      $cloudArchiveTextR01613 -notmatch 'OrderBy\(file\s*=>\s*IsMediaFile\(file\.Extension\)\s*\?\s*0\s*:\s*1\)' -or
      $cloudArchiveTextR01613 -notmatch 'cloud\.archive\.deferred\.summary' -or
      $cloudArchiveTextR01613 -notmatch 'copied\s*>\s*0\s*\?\s*now\s*:\s*previous\.LastSyncUtc' -or
      $cloudArchiveTextR01613 -notmatch 'CopyAndHashAsync' -or
      $cloudArchiveTextR01613 -notmatch 'ArrayPool<byte>\.Shared\.Rent\(CopyBufferBytes\)' -or
      $cloudArchiveTextR01613 -notmatch 'FileShare\.Read\s*,' -or
      $cloudArchiveTextR01613 -notmatch 'WaitForExpectedLengthAsync' -or
      $cloudArchiveTextR01613 -notmatch 'DestinationLengthSettleAttempts\s*=\s*5') {
    $contractErrors.Add('R016.13/cloud: arquivamento contínuo não possui cópia atômica/checksum/gate de retenção/resiliência ou hardening de I/O para mídia flash')
  }
  if ($cloudArchiveTextR01613 -match 'sourceAfter\.LastWriteTimeUtc\s*!=\s*expectedWrite') {
    $contractErrors.Add('R016.13/cloud: verificação voltou a rejeitar fragmentos por igualdade exata de LastWriteTimeUtc')
  }
  if ($cloudArchiveTextR01613 -match 'Directory\.Delete\(dayDirectory,\s*recursive:\s*true\)') {
    $contractErrors.Add('R016.13/cloud: serviço de nuvem voltou a apagar dias por fora do catálogo')
  }
}
if ($appSettingsR01613 -notmatch 'CloudArchiveEnabled' -or
    $appSettingsR01613 -notmatch 'CloudArchiveDirectory' -or
    $appSettingsR01613 -notmatch 'RemoveLocalAfterArchive' -or
    $appSettingsR01613 -notmatch 'CloudArchiveBufferGB' -or
    $appSettingsR01613 -notmatch 'PlaybackCacheGB') {
  $contractErrors.Add('R016.13/cloud: StorageSettings sem configuração de arquivo/cache')
}
if ($settingsStoreR01613 -notmatch 'ConfigVersion\s*<\s*18' -or
    $settingsStoreR01613 -notmatch 'CloudArchiveEnabled\s*=\s*false' -or
    $settingsStoreR01613 -notmatch 'CloudArchiveBufferGB') {
  $contractErrors.Add('R016.13/cloud: migração v17->v18 ausente')
}
if ($programR01613 -notmatch 'new\s+CloudArchiveService\(' -or
    $programR01613 -notmatch 'cloudArchive\.Start' -or
    $programR01613 -notmatch 'cloudArchive\.CanDeleteDay' -or
    $programR01613 -notmatch 'LocalSpoolRootDirectory' -or
    $programR01613 -notmatch 'ArchiveRootDirectory') {
  $contractErrors.Add('R016.13/cloud: composition root não separa spool local e arquivo em nuvem')
}
if ($libraryR01613 -notmatch 'StorageLocation\s*=\s*"Local"' -or
    $libraryR01613 -notmatch 'IsCloudArchived' -or
    $libraryR01613 -notmatch 'TimeSpan\.FromMinutes\(5\)' -or
    $libraryR01613 -notmatch 'PlaybackCacheGB' -or
    $libraryR01613 -notmatch 'TryDeleteSnapshot\(snapshot\.Path\)' -or
    $libraryR01613 -notmatch 'TryDeleteSnapshot\(segmentSnapshot\)') {
  $contractErrors.Add('R016.13/cloud: biblioteca não lista/hidrata arquivo remoto com cache limitado e cleanup de snapshots temporários')
}
if ($settingsViewR01613 -notmatch 'Arquivar continuamente em pasta sincronizada' -or
    $settingsViewR01613 -notmatch 'Google Drive Desktop' -or
    $settingsViewR01613 -notmatch 'Buffer local com nuvem \(GB\)' -or
    $settingsViewR01613 -notmatch 'Cache de reprodução \(GB\)') {
  $contractErrors.Add('R016.13/cloud: UI de arquivo em nuvem/cache não está exposta')
}
if ($retentionR01613 -notmatch 'CloudArchiveBufferGB' -or
    $retentionR01613 -notmatch 'cloudBufferActive' -or
    $retentionR01613 -notmatch '"cloud-buffer-cap"') {
  $contractErrors.Add('R016.13/cloud: retenção não aplica o cap específico do buffer local')
}
if ($captureR01613 -notmatch 'mpdecimate=max=' -or
    $captureR01613 -notmatch 'fps_mode:v' -or
    $captureR01613 -notmatch 'surveillanceMode\s*&&\s*r\.LowMemoryMode\s*\?\s*"16"' -or
    $captureR01613 -notmatch 'compressedCapture\s*\?\s*"16M"\s*:\s*"24M"' -or
    $captureR01613 -notmatch 'r\.LowMemoryMode\s*\?\s*"24M"\s*:\s*"64M"' -or
    $captureR01613 -notmatch '"-filter_threads",\s*"1"' -or
    $captureR01613 -notmatch '"-nostats"' -or
    $captureR01613 -notmatch '"-loglevel",\s*"warning"') {
  $contractErrors.Add('R016.13: pipeline adaptativo/VFR/baixo consumo/log silencioso incompleto')
}
if ($captureR01613 -notmatch '"conservative"\s*=>\s*\(64\s*\*\s*18,\s*64\s*\*\s*8,\s*0\.45\)' -or
    $captureR01613 -notmatch '"economy"\s*=>\s*\(64\s*\*\s*96,\s*64\s*\*\s*32,\s*0\.70\)' -or
    $captureR01613 -notmatch '_\s*=>\s*\(64\s*\*\s*64,\s*64\s*\*\s*24,\s*0\.65\)' -or
    $captureR01613 -notmatch 'Ceiling\(maxFps\s*/\s*\(double\)minFps\)\s*-\s*1') {
  $contractErrors.Add('R016.13: calibração de thresholds adaptativos/piso de FPS divergiu do perfil validado em campo')
}
if ($captureR01613 -notmatch '"-use_video_device_timestamps",\s*"false"' -or
    $captureR01613 -notmatch 'plan\.NeedsFpsConversion\s*\|\|\s*settings\.AdaptiveRecordingEnabled') {
  $contractErrors.Add('R016.13: captura adaptativa sem wallclock DirectShow ou normalização temporal obrigatória')
}
$mpdecimatePosR01613 = $captureR01613.IndexOf('filters.Add(' + [Environment]::NewLine + '                    $"mpdecimate=')
if ($mpdecimatePosR01613 -lt 0) { $mpdecimatePosR01613 = $captureR01613.IndexOf('mpdecimate=max=') }
$drawtextPosR01613 = $captureR01613.IndexOf('drawtext=')
if ($mpdecimatePosR01613 -lt 0 -or $drawtextPosR01613 -lt 0 -or $mpdecimatePosR01613 -ge $drawtextPosR01613) {
  $contractErrors.Add('R016.13: timestamp precisa ser aplicado depois da análise de movimento')
}
if ($encoderR01613 -notmatch 'EncoderKind\.HevcAmf[\s\S]{0,260}"-rc",\s*"vbr_peak"[\s\S]{0,180}"-b:v",\s*targetArg' -or
    $encoderR01613 -notmatch 'EncoderKind\.H264Amf[\s\S]{0,260}"-rc",\s*"vbr_peak"[\s\S]{0,180}"-b:v",\s*targetArg' -or
    $encoderR01613 -notmatch 'EncoderKind\.HevcNvenc[\s\S]{0,260}"-b:v",\s*targetArg' -or
    $encoderR01613 -notmatch 'QsvAdaptive\("hevc_qsv",\s*targetArg' -or
    $encoderR01613 -notmatch '"-cq"' -or
    $encoderR01613 -notmatch '"-crf"' -or
    $encoderR01613 -notmatch 'BuildArguments\(settings\)') {
  $contractErrors.Add('R016.13: modo adaptativo precisa manter orçamento/teto de bitrate nos encoders de hardware')
}
if ($encoderR01613 -match '"-rc",\s*"qvbr"' -or
    $encoderR01613 -match '"-b:v",\s*"0"') {
  $contractErrors.Add('R016.13: rate-control adaptativo voltou a modo sem orçamento confiável de armazenamento')
}
if ($encoderR01613 -notmatch 'BuildCacheKey\(normalizedPreference,\s*settings\)' -or
    $encoderR01613 -notmatch 'QualityPreset' -or
    $encoderR01613 -notmatch 'VideoBitrateKbps' -or
    $encoderR01613 -notmatch 'VideoMaxBitrateKbps') {
  $contractErrors.Add('R016.13: cache de probe não diferencia combinações de qualidade/bitrate')
}
if ($coordinatorText -notmatch 'settings:\s*_settings\.Recording' -or
    $preflightR01613 -notmatch 'settings:\s*_settings\.Recording') {
  $contractErrors.Add('R016.13: gravação/preflight não usam as mesmas opções adaptativas no probe')
}
if ($libraryR01613 -notmatch 'windows\.Skip\(3\)' -or $libraryR01613 -notmatch 'thumbs\.Skip\(200\)') {
  $contractErrors.Add('R016.13: cache de playback ainda não possui limites explícitos')
}
if ($libraryR01613 -notmatch 'var cacheDirectory = GetPlaybackCacheDirectory\(\)' -or
    $libraryR01613 -notmatch 'GetThumbnailAsync[\s\S]{0,4000}File\.SetLastWriteTimeUtc\(output,\s*DateTime\.UtcNow\)' -or
    $libraryR01613 -notmatch 'CleanupOldPlaybackCache\(cacheDirectory(?:,\s*GetPlaybackCacheLimitGiB\(\))?\)') {
  $contractErrors.Add('R016.13: cache de thumbnails não aplica LRU/cleanup de forma compilável')
}
if ($settingsViewR01613 -notmatch 'Gravação adaptativa' -or
    $settingsViewR01613 -notmatch 'FPS mínimo parado' -or
    $settingsViewR01613 -notmatch 'Modo PC fraco') {
  $contractErrors.Add('R016.13: controles adaptativos não estão expostos na UI')
}
if ($settingsViewR01613 -notmatch 'case 1: // Equilibrada[\s\S]{0,180}_fps\.Value\s*=\s*20') {
  $contractErrors.Add('R016.13: novas instalações não usam 20 fps como teto padrão do perfil Equilibrado')
}


# R016.13/UX: superfície compacta, tema consistente e complexidade avançada sob demanda.
$uiStylePathR01613 = Join-Path $Root 'CameraGuard.App\UiStyle.cs'
if (-not (Test-Path $uiStylePathR01613 -PathType Leaf)) {
  $contractErrors.Add('R016.13/UX: UiStyle.cs ausente')
} else {
  $uiStyleTextR01613 = Get-Content $uiStylePathR01613 -Raw -Encoding UTF8
  if ($uiStyleTextR01613 -notmatch 'ApplyForm' -or $uiStyleTextR01613 -notmatch 'StyleButton' -or $uiStyleTextR01613 -notmatch 'ApplyGrid') {
    $contractErrors.Add('R016.13/UX: tema comum não cobre formulário/botão/grid')
  }
}
$historyUxTextR01613 = Get-Content (Join-Path $Root 'CameraGuard.App\HistoryForm.cs') -Raw -Encoding UTF8
$playerUxTextR01613 = Get-Content (Join-Path $Root 'CameraGuard.App\CameraGuardPlayerForm.cs') -Raw -Encoding UTF8
if ($settingsViewR01613 -notmatch 'Ajustes avançados' -or
    $settingsViewR01613 -notmatch 'UpdateRecordingSummary' -or
    $historyUxTextR01613 -notmatch 'UiStyle\.ApplyGrid' -or
    $playerUxTextR01613 -notmatch 'new Size\(900,\s*580\)') {
  $contractErrors.Add('R016.13/UX: simplificação/polimento visual regrediu')
}

if ($settingsViewR01613 -notmatch 'NewRecordingGrid\(\)' -or
    $settingsViewR01613 -notmatch 'var\s+scroll\s*=\s*new\s+Panel[\s\S]{0,260}AutoScroll\s*=\s*true' -or
    $settingsViewR01613 -notmatch 'advanced\.Visible\s*=\s*!advanced\.Visible' -or
    $settingsViewR01613 -notmatch 'ColumnStyles\.Add\(new ColumnStyle\(SizeType\.Absolute,\s*150F\)\)' -or
    $settingsViewR01613 -match 'ScrollControlIntoView\(advanced\)' -or
    $settingsViewR01613 -match 'root\.RowStyles\[3\]') {
  $contractErrors.Add('R016.13/UX: seção avançada perdeu o layout homogêneo/rolagem vertical única')
}


# R016.13/CFTV: perfil de vigilância de baixo armazenamento + diagnóstico acionável.
$diagnosticsCctv = Get-Content (Join-Path $Root 'CameraGuard.App\Diagnostics\DiagnosticsService.cs') -Raw -Encoding UTF8
if ($diagnosticsCctv -notmatch 'Último arquivo arquivado') { $contractErrors.Add('R016.13/cloud: diagnóstico não expõe o último arquivo arquivado') }
$programCctv = Get-Content (Join-Path $Root 'CameraGuard.App\Program.cs') -Raw -Encoding UTF8

if ($settingsViewR01613 -notmatch 'CFTV / Vigilância' -or
    $settingsViewR01613 -notmatch 'case 3: // CFTV / Vigilância[\s\S]{0,1000}_width\.Value\s*=\s*1280[\s\S]{0,300}_height\.Value\s*=\s*720[\s\S]{0,300}_fps\.Value\s*=\s*20' -or
    $settingsViewR01613 -notmatch '_videoBitrate\.Value\s*=\s*500' -or
    $settingsViewR01613 -notmatch '_videoMaxBitrate\.Value\s*=\s*800' -or
    $settingsViewR01613 -notmatch '_adaptiveMinFps\.Value\s*=\s*2' -or
    $settingsViewR01613 -notmatch '_motionProfile\.SelectedIndex\s*=\s*1') {
  $contractErrors.Add('R016.13/CFTV: preset de vigilância não mantém 720p/teto 20fps/piso 2fps/500-800 kbps')
}
if ($captureR01613 -notmatch 'surveillanceMode' -or
    $captureR01613 -notmatch 'hqdn3d=1\.5:1\.5:4\.5:4\.5') {
  $contractErrors.Add('R016.13/CFTV: filtro de redução de ruído pré-mpdecimate ausente')
}
if ($encoderR01613 -notmatch '"surveillance"\s*=>\s*33' -or
    $encoderR01613 -notmatch 'softwareThreads\s*=\s*lowMemory\s*\?\s*"1"' -or
    $encoderR01613 -notmatch 'hardwareFirst' -or
    $encoderR01613 -notmatch 'HardwareAccelerated') {
  $contractErrors.Add('R016.13/CFTV: fallback leve/hardware-first/1 thread ou diagnóstico de hardware ausente')
}
if ($diagnosticsCctv -notmatch 'LastSelection' -or
    $diagnosticsCctv -notmatch 'Falhas dos probes anteriores' -or
    $diagnosticsCctv -notmatch 'RAM CameraGuard' -or
    $diagnosticsCctv -notmatch 'RAM FFmpeg' -or
    $diagnosticsCctv -notmatch 'RAM total CameraGuard\+FFmpeg' -or
    $diagnosticsCctv -notmatch 'Heap gerenciado atual' -or
    $diagnosticsCctv -notmatch 'Diagnosticos') {
  $contractErrors.Add('R016.13/CFTV: diagnóstico não expõe encoder/probes/RAM App+FFmpeg+GC nem espelha para a raiz')
}
if ($programCctv -notmatch 'DiagnosticsService\(settings,\s*storage,\s*disk,\s*runner,\s*encoderSelector') {
  $contractErrors.Add('R016.13/CFTV: DiagnosticsService não recebe EncoderSelector')
}


# R016.13/appliance: memória residente e housekeeping não devem pesar no caminho quente.
if ($mainFormR01613 -notmatch 'Func<SettingsView>\s+_settingsViewFactory' -or
    $mainFormR01613 -notmatch 'EnsureSettingsView\(\)' -or
    $programR01613 -notmatch 'Func<SettingsView>\s+settingsViewFactory') {
  $contractErrors.Add('R016.13/appliance: SettingsView não é lazy/on-demand')
}
if ($programR01613 -notmatch 'maintenance\.Start\(initialDelay:\s*TimeSpan\.FromMinutes\(5\)\)' -or
    $programR01613 -notmatch 'moduleHealth\.Start\(initialDelay:\s*TimeSpan\.FromMinutes\(2\)\)' -or
    $maintenanceR01613 -notmatch 'TimeSpan\?\s+initialDelay') {
  $contractErrors.Add('R016.13/appliance: housekeeping ainda compete com boot/autostart')
}
if ($coordinatorText -notmatch '_lastPipelineActivityScanUtc' -or
    $coordinatorText -notmatch '_lastDailyManifestRefreshUtc' -or
    $coordinatorText -notmatch 'PeriodicTimer\(TimeSpan\.FromSeconds\(5\)\)' -or
    $coordinatorText -notmatch 'TimeSpan\.FromSeconds\(30\)' -or
    $coordinatorText -notmatch 'TimeSpan\.FromSeconds\(20\)' -or
    $coordinatorText -notmatch 'TimeSpan\.FromSeconds\(5\)') {
  $contractErrors.Add('R016.13/appliance: polling/sync/rebuild quente do recorder não foi reduzido')
}
if ($retentionR01613 -notmatch 'var\s+localBytes\s*=\s*GetLocalRecordingBytes\(\)' -or
    $retentionR01613 -notmatch 'reclaimedThisPass') {
  $contractErrors.Add('R016.13/appliance: retenção ainda pode reenumerar toda a árvore após cada dia')
}
if ($appProjectR01613 -notmatch 'System\.GC\.ConserveMemory' -or
    $appProjectR01613 -notmatch '<ServerGarbageCollection>false</ServerGarbageCollection>') {
  $contractErrors.Add('R016.13/appliance: política moderada de GC para memória baixa ausente')
}
if ($batteryText -notmatch 'recordingBeforeDelay' -or
    $batteryText -notmatch 'TimeSpan\.FromMinutes\(1\)' -or
    $batteryText -notmatch 'TimeSpan\.FromSeconds\(20\)') {
  $contractErrors.Add('R016.13/appliance: BatterySafety ainda acorda com frequência alta quando o recorder está ocioso')
}
if ($bootstrapR01613 -notmatch 'Get-BuildResourcePolicy' -or
    $bootstrapR01613 -notmatch '--disable-parallel' -or
    $bootstrapR01613 -notmatch '--disable-build-servers' -or
    $bootstrapR01613 -notmatch 'UseSharedCompilation=false' -or
    $bootstrapR01613 -notmatch 'build-server shutdown' -or
    $bootstrapR01613 -notmatch 'Invoke-DotnetLogged[\s\S]{0,800}ForEach-Object' -or
    $publishR01613 -notmatch 'Get-PublishBuildNodes' -or
    $publishR01613 -notmatch '--disable-build-servers' -or
    $publishR01613 -notmatch 'RestoreDisableParallel=true' -or
    $publishR01613 -notmatch '/nr:false') {
  $contractErrors.Add('R016.13/appliance: build/publish não adaptam paralelismo à RAM, não desativam servidores/cache no modo fraco ou acumulam saída do MSBuild')
}

# R016.13/Gate 3: promoção para pasta sincronizada não deve apagar a release inteira nem
# reescrever binários idênticos. Um FFmpeg ativo só pode ser encerrado se os bytes realmente
# mudaram e a tentativa de substituir exatamente .\publish\ffmpeg\ffmpeg.exe falhar.
if ($publishR01613 -notmatch 'Stop-BundledFfmpegForReplacement' -or
    $publishR01613 -notmatch 'Sync-ReleaseDirectory' -or
    $publishR01613 -notmatch 'Get-FileSha256' -or
    $publishR01613 -notmatch 'Test-FilesIdentical' -or
    $publishR01613 -notmatch "return 'unchanged'" -or
    $publishR01613 -notmatch '\$isBundledFfmpeg\s+-and\s+-not\s+\$cleanupAttempted' -or
    $publishR01613 -notmatch 'taskkill\.exe' -or
    $publishR01613 -match 'Stop-OrphanedBundledFfmpeg\s+\$Out' -or
    $publishR01613 -match 'Remove-ReleaseDirectory\s+\$Out') {
  $contractErrors.Add('R016.13/Gate3: promoção ainda toca FFmpeg idêntico, encerra processo cedo demais ou não tem fallback seletivo para substituição real')
}


# R016.13: harness físico deve medir a arquitetura adaptativa sem depender de entrada manual da pasta.
$metricsR01613 = Get-Content (Join-Path $Root 'scripts\collect-runtime-metrics.ps1') -Raw -Encoding UTF8
$hardwareCmdR01613 = Get-Content (Join-Path $Root '01_TESTAR_HARDWARE.cmd') -Raw -Encoding UTF8
if ($hardwareValidationText -notmatch "-Version\s+'0\.16\.0'" -or
    $hardwareValidationText -notmatch "patch\s*=\s*'R016\.13'" -or
    $hardwareValidationText -notmatch 'Resolve-RecordingRoot' -or
    $hardwareValidationText -notmatch 'adaptive-test-context\.json' -or
    $hardwareValidationText -notmatch 'static-scene-start' -or
    $hardwareValidationText -notmatch 'movement-phase-start') {
  $contractErrors.Add('R016.13: harness físico não está alinhado à versão/adaptação atual')
}
if ($metricsR01613 -notmatch 'Resolve-MediaScanRoot' -or
    $metricsR01613 -notmatch 'StorageSampleEvery' -or
    $metricsR01613 -notmatch 'estimatedGrowthGBPerHour' -or
    $metricsR01613 -notmatch 'totalPrivateMemoryMB' -or
    $metricsR01613 -notmatch 'privateMemorySlopeMBPerHour' -or
    $metricsR01613 -notmatch "patch\s*=\s*'R016\.13'") {
  $contractErrors.Add('R016.13: coletor de métricas não cobre GB/h + memória App/FFmpeg + tendência')
}
if ($integratedText -notmatch "patch='R016\.13'" -or
    $integratedText -notmatch 'adaptive-runtime-metrics' -or
    $integratedText -notmatch 'estimatedGrowthGBPerHour') {
  $contractErrors.Add('R016.13: relatório integrado ainda não agrega métricas adaptativas da rodada')
}
if ($integratedText -notmatch "source -eq 'runtime\.monitor\.started'" -or
    $integratedText -notmatch 'Nenhuma exceção global relevante') {
  $contractErrors.Add('R016.13: agregador ainda trata o evento de inicialização do RuntimeFaultMonitor como falha')
}
if ($hardwareCmdR01613 -notmatch 'R016\.13' -or $hardwareCmdR01613 -notmatch 'MetricsMinutes 30') {
  $contractErrors.Add('R016.13: wrapper físico não inicia ensaio adaptativo de 30 min')
}




# R015.33+: seek fino, início determinístico no VLC e patch exibido coerente com o manifesto.
if ($libraryText -notmatch '--start-time=0') { $contractErrors.Add('R015.33: VLC pode reabrir em posição lembrada em vez do início') }
$manifestForContractPath = Join-Path $Root 'source-manifest.json'
try {
  $manifestForContract = Get-Content $manifestForContractPath -Raw -Encoding UTF8 | ConvertFrom-Json
  $expectedPatch = [string]$manifestForContract.generatedFor
  if ([string]::IsNullOrWhiteSpace($expectedPatch) -or $expectedPatch -notmatch '^R\d{3}\.\d+$') {
    $contractErrors.Add('source-manifest sem generatedFor válido para comparar o patch da UI')
  } else {
    $patchPattern = 'CurrentPatch\s*=\s*"' + [regex]::Escape($expectedPatch) + '"'
    if ($mainFormText -notmatch $patchPattern) {
      $contractErrors.Add("MainForm não expõe patch atual do source-manifest ($expectedPatch)")
    }
  }
} catch {
  $contractErrors.Add("não foi possível ler generatedFor do source-manifest: $($_.Exception.Message)")
}









# R016.13+: validacao Windows deve seguir o modelo auto-orquestrado usado nos projetos maduros.
$fullValidationRootCmdPath = Join-Path $Root 'RODAR_VALIDACAO_COMPLETA_CAMERAGUARD.cmd'
$fullValidationCmdPath = Join-Path $Root 'scripts\run_cameraguard_full_validation.cmd'
$fullValidationPs1Path = Join-Path $Root 'scripts\run_cameraguard_full_validation.ps1'
$buildEntryPath = Join-Path $Root '00_BUILD_E_VALIDAR.cmd'
if (-not (Test-Path $fullValidationRootCmdPath -PathType Leaf)) { $contractErrors.Add('R016.13/full-validation: launcher raiz ausente') }
if (-not (Test-Path $fullValidationCmdPath -PathType Leaf)) { $contractErrors.Add('R016.13/full-validation: launcher scripts ausente') }
if (-not (Test-Path $fullValidationPs1Path -PathType Leaf)) { $contractErrors.Add('R016.13/full-validation: runner PowerShell ausente') }
if (Test-Path $buildEntryPath -PathType Leaf) {
  $buildEntryText = Get-Content $buildEntryPath -Raw -Encoding UTF8
  if ($buildEntryText -notmatch 'RODAR_VALIDACAO_COMPLETA_CAMERAGUARD\.cmd') { $contractErrors.Add('R016.13/full-validation: 00_BUILD_E_VALIDAR não delega ao runner completo') }
}
if (Test-Path $fullValidationPs1Path -PathType Leaf) {
  $fullValidationText = Get-Content $fullValidationPs1Path -Raw -Encoding UTF8
  foreach ($required in @('windows-full-validation','Save-WindowScreenshot','Get-UiTree','RecordingSeconds','diagnostic-under-test.txt','processes-recording-start.json','windows-events.json','LATEST_RUN.json','storage_choose_buttons_not_horizontally_clipped')) {
    if ($fullValidationText -notmatch [regex]::Escape($required)) { $contractErrors.Add("R016.13/full-validation: runner não protege evidência $required") }
  }
  if ($fullValidationText -notmatch 'Iniciar grava' -or $fullValidationText -notmatch 'Parar grava') { $contractErrors.Add('R016.13/full-validation: runner não executa gravação física curta') }
  if ($fullValidationText -notmatch "'Dispositivos','Gravação','Armazenamento','Aplicativo'") { $contractErrors.Add('R016.13/full-validation: runner não percorre todas as subabas de Configurações') }
  foreach ($watchdogContract in @('GateTimeoutSeconds','GateSilenceTimeoutSeconds','GateInitialOutputTimeoutSeconds','RedirectStandardOutput','taskkill.exe','aguardando primeira saida','NativeArgs','gatePassByEvidence','Write-EvidenceHashes','Finalize-Evidence','Try-GetRootElement','Dismiss-ActiveDialogs','PostMessage','TESTES_RUNTIME','preexisting_cameraguard_cleanup','preexisting_ffmpeg_cleanup','runner-exception-cleanup','Stop-CameraGuardPublishProcesses','Stop-CameraGuardFfmpegOrphans','LastBootUpTime')) {
    if ($fullValidationText -notmatch [regex]::Escape($watchdogContract)) { $contractErrors.Add("R016.13/full-validation: runner não protege travamento/finalização do Gate ($watchdogContract)") }
  }
  if ($fullValidationText -match 'function\s+Invoke-LoggedNative\s*\([^)]*\$Args') { $contractErrors.Add('R016.13/full-validation: runner não deve usar $Args como parâmetro; colide com variável automática do PowerShell') }
  if ($fullValidationText -match '(?i)function\s+(?:Test-ProcessAlive|Wait-ProcessGone)\s*\([^)]*\$Pid\b' -or $fullValidationText -match '(?i)\$Pid\s*=') { $contractErrors.Add('R016.13/full-validation: runner não deve usar $Pid como parâmetro/variável; colide com a variável automática somente-leitura $PID do PowerShell') }
  if ($fullValidationText -match 'function\s+Dismiss-ActiveDialog\s*\{') { $contractErrors.Add('R016.13/full-validation: runner não deve voltar ao dismiss modal cego por SendKeys; use Dismiss-ActiveDialogs direcionado ao hwnd') }
  if ($fullValidationText -notmatch 'function\s+Get-DiagnosticSearchDirs[\s\S]{0,2600}TESTES_RUNTIME' -or
      $fullValidationText -notmatch 'function\s+Find-NewDiagnostic[\s\S]{0,1400}Get-DiagnosticSearchDirs') {
    $contractErrors.Add('R016.13/full-validation: busca de diagnóstico não cobre a raiz TESTES_RUNTIME do modo Drive')
  }
  if ($fullValidationText -match 'Test-Path\s+\$diag\s+-PathType\s+Container\s+-and') {
    $contractErrors.Add('R016.13/full-validation: busca de diagnóstico usa -and dentro da chamada Test-Path; parentetize Test-Path antes do operador lógico no PowerShell 5.1')
  }
  if ($fullValidationText -notmatch 'if\(\(Test-Path\s+\$diag\s+-PathType\s+Container\)\s+-and\s+-not\s+\$dirs\.Contains\(\$diag\)\)') {
    $contractErrors.Add('R016.13/full-validation: Get-DiagnosticSearchDirs não protege a combinação Test-Path + deduplicação com parênteses')
  }
  if ($fullValidationText -notmatch "Stop-CameraGuardPublishProcesses 'runner-exception-cleanup'" -or
      $fullValidationText -notmatch "Stop-CameraGuardFfmpegOrphans 'runner-exception-cleanup'") {
    $contractErrors.Add('R016.13/full-validation: exceção do runner pode deixar CameraGuard/FFmpeg do publish órfãos')
  }
  if ($fullValidationText -notmatch 'function\s+Stop-CameraGuardFfmpegOrphans[\s\S]{0,4200}taskkill\.exe' -or
      $fullValidationText -notmatch 'function\s+Stop-CameraGuardFfmpegOrphans[\s\S]{0,5200}Win32_Process' -or
      $fullValidationText -notmatch 'function\s+Wait-ProcessGone') {
    $contractErrors.Add('R016.13/full-validation: cleanup de FFmpeg órfão precisa de kill escalonado + espera/rechecagem')
  }
  if ($fullValidationText -match 'return\s+@\(\$list\)') { $contractErrors.Add('R016.13/full-validation: Get-UiTree não deve converter List[object] com @($list) no Windows PowerShell 5.1') }
  if ($fullValidationText -notmatch 'return\s+\$list\.ToArray\(\)') { $contractErrors.Add('R016.13/full-validation: Get-UiTree precisa materializar List[object] via ToArray() para evitar PSToObjectArrayBinder') }
  if ($fullValidationText -match '2>&1\s*\|\s*Tee-Object') { $contractErrors.Add('R016.13/full-validation: Gate não deve voltar ao pipe síncrono powershell -> Tee-Object') }
  if ($fullValidationText -notmatch 'Post-recording checks use only UI trees already captured' -or
      $fullValidationText -notmatch "'history_ui_present'" -or
      $fullValidationText -notmatch "'support_ui_present'" -or
      $fullValidationText -notmatch "'update_check_result_visible'") {
    $contractErrors.Add('R016.13/full-validation: pós-gravação deve usar evidência de UI já capturada, sem nova varredura live suscetível a hang COM')
  }
  if ($fullValidationText -match "'history_window_smoke'" -or
      $fullValidationText -match "'support_bundle_invoked'" -or
      $fullValidationText -match "'update_check_invoked'") {
    $contractErrors.Add('R016.13/full-validation: runner reintroduziu interações live pós-gravação que podem bloquear UIAutomation')
  }
}
if ($settingsViewTextR01525 -notmatch 'BuildResponsivePathPicker\(_cloudArchiveDirectory,\s*_cloudArchiveBrowse\)' -or
    $settingsViewTextR01525 -notmatch 'ColumnStyle\(SizeType\.Percent,\s*100F\)' -or
    $settingsViewTextR01525 -notmatch 'ColumnStyle\(SizeType\.AutoSize\)') {
  $contractErrors.Add('R016.13/UX: seletores de pasta de Armazenamento podem esconder o botão Escolher em largura reduzida')
}

if ($contractErrors.Count) { throw "Contratos de integração falharam: $($contractErrors -join '; ')" }








# Verifica integridade do snapshot contra o source-manifest antes de compilar.
$manifestPath = Join-Path $Root 'source-manifest.json'
$manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$manifestErrors = New-Object System.Collections.Generic.List[string]
# R015.11: arquivos UTF-8 sem BOM do snapshot devem ser lidos explicitamente como UTF-8 no Windows PowerShell 5.1.
foreach ($entry in @($manifest.files)) {
  $relative = [string]$entry.path
  $nativeRelative = $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)
  $full = Join-Path $Root $nativeRelative
  if (-not (Test-Path $full -PathType Leaf)) {
    $manifestErrors.Add("ausente: $relative")
    continue
  }
  $item = Get-Item $full
  if ([int64]$entry.bytes -ne [int64]$item.Length) {
    $manifestErrors.Add("tamanho divergente: $relative (manifest=$($entry.bytes), atual=$($item.Length))")
    continue
  }
  $actualHash = (Get-FileHash $full -Algorithm SHA256).Hash.ToLowerInvariant()
  $expectedHash = ([string]$entry.sha256).ToLowerInvariant()
  if ($actualHash -ne $expectedHash) { $manifestErrors.Add("sha256 divergente: $relative") }
}
if ($manifestErrors.Count) {
  throw "Source manifest falhou: $($manifestErrors -join '; ')"
}








$result = [ordered]@{
  status='PASS'; generatedAt=(Get-Date).ToString('o'); projects=$projects.Count; csharpFiles=$cs.Count;
  linkedHistoricalSources=$false; version='0.16.0'; manifestEntries=@($manifest.files).Count; manifestIntegrity='PASS'
}
$result | ConvertTo-Json | Set-Content (Join-Path $Root 'prebuild-audit-result.json') -Encoding UTF8
Write-Host "Prebuild audit: PASS - $($projects.Count) projetos / $($cs.Count) fontes C# / $(@($manifest.files).Count) hashes verificados" -ForegroundColor Green