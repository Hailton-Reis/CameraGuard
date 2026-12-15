param(
    [string]$Version = "0.16.0",
    [string]$PublishDir = (Join-Path $PSScriptRoot "..\publish"),
    [switch]$InstallMissingTools
)
$ErrorActionPreference = "Stop"
& (Join-Path $PSScriptRoot "verify-release.ps1") -PublishDir $PublishDir -Version $Version

function Find-InnoSetupCompiler {
    $candidates = @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles(x86)\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    ) | Where-Object { $_ -and (Test-Path $_ -PathType Leaf) }

    $candidate = $candidates | Select-Object -First 1
    if ($candidate) { return $candidate }

    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($command) { return $command.Source }

    return $null
}

function Install-InnoSetupIfMissing {
    param([switch]$AllowInstall)

    $existing = Find-InnoSetupCompiler
    if ($existing) { return $existing }

    if (-not $AllowInstall) {
        throw "Inno Setup 6 não encontrado. Execute novamente pelo 02_GERAR_INSTALADOR.cmd para permitir a instalação automática, ou instale o Inno Setup manualmente."
    }

    $winget = Get-Command winget.exe -ErrorAction SilentlyContinue
    if (-not $winget) {
        throw "Inno Setup 6 não encontrado e o winget também não está disponível. Instale o App Installer/winget ou baixe o Inno Setup 6 em https://jrsoftware.org/isdl.php e execute novamente."
    }

    Write-Host "Inno Setup 6 não encontrado. Tentando instalar automaticamente via winget..." -ForegroundColor Yellow
    & $winget.Source install --id JRSoftware.InnoSetup -e --accept-package-agreements --accept-source-agreements --disable-interactivity
    $wingetExit = $LASTEXITCODE

    Start-Sleep -Seconds 2
    $installed = Find-InnoSetupCompiler
    if ($installed) {
        Write-Host "Inno Setup 6 disponível em: $installed" -ForegroundColor Green
        return $installed
    }

    throw "A instalação automática do Inno Setup não ficou disponível (winget exit $wingetExit). Instale manualmente em https://jrsoftware.org/isdl.php e execute novamente."
}

$compiler = Install-InnoSetupIfMissing -AllowInstall:$InstallMissingTools
$iss = Join-Path $PSScriptRoot "..\installer\CameraGuard.iss"

# R016.11: política oficial da v1.0 é per-user, sem UAC e sem encerramento forçado.
# Falhe cedo se o script do Inno Setup divergir desses invariantes.
$issText = Get-Content $iss -Raw -Encoding UTF8
$installerPolicyChecks = @(
    @{ Pattern = '(?mi)^\s*DefaultDirName=\{localappdata\}\\Programs\\CameraGuard\s*$'; Message = 'DefaultDirName deve permanecer em LocalAppData\Programs\CameraGuard.' },
    @{ Pattern = '(?mi)^\s*PrivilegesRequired=lowest\s*$'; Message = 'PrivilegesRequired deve permanecer lowest (sem admin).' },
    @{ Pattern = '(?mi)^\s*AppMutex=Local\\CameraGuard\.SingleInstance\s*$'; Message = 'AppMutex deve usar o mesmo mutex da aplicação.' },
    @{ Pattern = '(?mi)^\s*CloseApplications=no\s*$'; Message = 'Setup não pode encerrar o CameraGuard à força.' },
    @{ Pattern = '(?mi)^\s*SetupLogging=yes\s*$'; Message = 'SetupLogging deve permanecer habilitado.' }
)
foreach ($check in $installerPolicyChecks) {
    if ($issText -notmatch $check.Pattern) {
        throw "Política do instalador R016.11 violada: $($check.Message)"
    }
}

& $compiler "/DMyAppVersion=$Version" "/DPublishDir=$PublishDir" $iss
if ($LASTEXITCODE -ne 0) { throw "Falha ao compilar o instalador." }

$root = Split-Path -Parent $PSScriptRoot
$outputDir = Join-Path $root 'installer-output'
$setupPath = Join-Path $outputDir "CameraGuard-Setup-$Version-win-x64.exe"
if (-not (Test-Path $setupPath -PathType Leaf)) {
    throw "Inno Setup concluiu, mas o instalador esperado não foi encontrado: $setupPath"
}

$requireCodeSigning = $env:CAMERAGUARD_REQUIRE_CODESIGN -eq '1'
$installerSignReport = Join-Path $outputDir 'codesign-installer-report.json'
& (Join-Path $PSScriptRoot 'sign-artifacts.ps1') `
    -Path @($setupPath) `
    -ReportPath $installerSignReport `
    -RequireSigning:$requireCodeSigning
if ($LASTEXITCODE -ne 0) { throw "Code signing do instalador falhou (exit $LASTEXITCODE)." }

$installerHash = (Get-FileHash $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
$installerInfo = Get-Item $setupPath
$signReport = Get-Content $installerSignReport -Raw -Encoding UTF8 | ConvertFrom-Json
$releaseInfo = [ordered]@{
    product = 'CameraGuard'
    version = $Version
    patch = 'R016.13'
    file = $installerInfo.Name
    bytes = $installerInfo.Length
    sha256 = $installerHash
    codeSigningStatus = [string]$signReport.status
    installScope = 'per-user'
    installRoot = '%LOCALAPPDATA%\Programs\CameraGuard'
    requiresAdmin = $false
    forcedAppClose = $false
    appMutex = 'Local\CameraGuard.SingleInstance'
    userDataRoot = '%LOCALAPPDATA%\CameraGuard'
    uninstallPreservesUserData = $true
    startupRegistryHive = 'HKCU'
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
}
$releaseInfo | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $outputDir 'installer-release.json') -Encoding UTF8

$policyInfo = [ordered]@{
    product = 'CameraGuard'
    patch = 'R016.13'
    version = $Version
    policy = 'per-user'
    installRoot = '%LOCALAPPDATA%\Programs\CameraGuard'
    privilegesRequired = 'lowest'
    requiresAdmin = $false
    appMutex = 'Local\CameraGuard.SingleInstance'
    closeApplications = $false
    restartApplications = $false
    setupLogging = $true
    settingsAndCatalogRoot = '%LOCALAPPDATA%\CameraGuard'
    recordingsRoot = 'configurável; não removida pelo uninstall'
    startupRegistryHive = 'HKCU'
    uninstallPreservesUserData = $true
    rationale = 'Notebook/uso individual: evita UAC e mantém permissões coerentes com config, logs e auto-start.'
    generatedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
}
$policyInfo | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $outputDir 'installer-policy.json') -Encoding UTF8

Write-Host "Instalador criado com sucesso: $setupPath" -ForegroundColor Green
Write-Host "Code signing: $($signReport.status). Hash/metadata: installer-release.json. Política: installer-policy.json" -ForegroundColor Cyan
