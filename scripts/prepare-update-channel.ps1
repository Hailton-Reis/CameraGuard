param(
    [string]$InstallerPath = "",
    [string]$OutputDir = (Join-Path $PSScriptRoot "..\artifacts\update-channel"),
    [Parameter(Mandatory=$true)][string]$PackageUrl,
    [string]$Version = "0.16.0",
    [string]$Patch = "R016.13",
    [string]$Channel = "stable",
    [string]$MinSupportedVersion = "0.16.0",
    [string]$ReleaseNotesUrl = "",
    [string]$PrivateKeyPath = $env:CAMERAGUARD_UPDATE_PRIVATE_KEY_PATH,
    [int]$MaxCachedPackages = 2,
    [int]$HealthGraceMinutes = 10
)

$ErrorActionPreference = "Stop"
$ExpectedEmbeddedPublicKeySha256 = "5ffc6e99d7ebed443e911373ab6eca4336716b51023938df642e731f12efbe80"
if ($PSVersionTable.PSVersion.Major -lt 7) {
    throw "A assinatura do canal requer PowerShell 7+ (pwsh), separado do Gate normal."
}
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($InstallerPath)) {
    $InstallerPath = Join-Path $root "installer-output\CameraGuard-Setup-$Version-win-x64.exe"
}
if (-not (Test-Path $InstallerPath -PathType Leaf)) {
    throw "Setup.exe não encontrado: $InstallerPath. Rode 02_GERAR_INSTALADOR.cmd antes de preparar o canal."
}
if (-not $PrivateKeyPath -or -not (Test-Path $PrivateKeyPath -PathType Leaf)) {
    throw "Informe -PrivateKeyPath ou CAMERAGUARD_UPDATE_PRIVATE_KEY_PATH. A chave privada nunca deve ficar dentro do repositório/Drive."
}
if ($PackageUrl -notmatch '^https://') { throw "PackageUrl deve usar HTTPS." }
if ($PackageUrl -notmatch '\.exe(?:\?|$)') { throw "PackageUrl deve apontar para o Setup.exe oficial." }
if ($ReleaseNotesUrl -and $ReleaseNotesUrl -notmatch '^https://') { throw "ReleaseNotesUrl deve usar HTTPS." }
if ($Channel -notmatch '^[a-z0-9][a-z0-9._-]{0,31}$') { throw "Channel inválido." }
if ($Patch -notmatch '^R\d{3}\.\d+$') { throw "Patch inválido." }
if ($MaxCachedPackages -lt 2 -or $MaxCachedPackages -gt 5) { throw "MaxCachedPackages deve ficar entre 2 e 5." }
if ($HealthGraceMinutes -lt 5 -or $HealthGraceMinutes -gt 120) { throw "HealthGraceMinutes deve ficar entre 5 e 120." }

New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$installer = Get-Item $InstallerPath
$packageCopy = Join-Path $OutputDir $installer.Name
$manifestPath = Join-Path $OutputDir "$Channel.json"
$publicKeyPath = Join-Path $OutputDir "update-public-key.pem"
Copy-Item $installer.FullName $packageCopy -Force

$package = Get-Item $packageCopy
$sha256 = (Get-FileHash $packageCopy -Algorithm SHA256).Hash.ToLowerInvariant()
$publishedAtUtc = [DateTimeOffset]::UtcNow.ToString("O")
$rollbackPolicy = "retain-previous-package"

$canonical = [string]::Join("`n", @(
    "1",
    "CameraGuard",
    $Channel.ToLowerInvariant(),
    $Version,
    $Patch,
    $publishedAtUtc,
    $PackageUrl,
    $sha256,
    ([string]$package.Length),
    $MinSupportedVersion,
    $ReleaseNotesUrl,
    $rollbackPolicy,
    ([string]$MaxCachedPackages),
    ([string]$HealthGraceMinutes)
))

$privatePem = Get-Content $PrivateKeyPath -Raw -Encoding UTF8
$rsa = [System.Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem($privatePem)

    # Nunca assine um canal com uma chave diferente daquela cuja chave publica
    # ja esta embutida no CameraGuard distribuido. Isso evita gerar um stable.json
    # formalmente valido que o proprio aplicativo recusaria.
    $publicDer = $rsa.ExportSubjectPublicKeyInfo()
    $actualPublicKeySha256 = [Convert]::ToHexString(
        [System.Security.Cryptography.SHA256]::HashData($publicDer)
    ).ToLowerInvariant()
    if ($actualPublicKeySha256 -ne $ExpectedEmbeddedPublicKeySha256) {
        throw "A chave privada informada nao corresponde a chave publica embutida no CameraGuard. Fingerprint esperado: $ExpectedEmbeddedPublicKeySha256; recebido: $actualPublicKeySha256"
    }

    $signature = $rsa.SignData(
        [System.Text.Encoding]::UTF8.GetBytes($canonical),
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)

    $verified = $rsa.VerifyData(
        [System.Text.Encoding]::UTF8.GetBytes($canonical),
        $signature,
        [System.Security.Cryptography.HashAlgorithmName]::SHA256,
        [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
    if (-not $verified) { throw "Auto-verificação da assinatura falhou." }

    $publicPem = $rsa.ExportSubjectPublicKeyInfoPem()
    Set-Content -Path $publicKeyPath -Value $publicPem -Encoding UTF8
}
finally {
    $rsa.Dispose()
}

$manifest = [ordered]@{
    schemaVersion = 1
    product = "CameraGuard"
    channel = $Channel.ToLowerInvariant()
    version = $Version
    patch = $Patch
    publishedAtUtc = $publishedAtUtc
    packageUrl = $PackageUrl
    packageSha256 = $sha256
    packageBytes = [int64]$package.Length
    minSupportedVersion = $MinSupportedVersion
    releaseNotesUrl = $(if ($ReleaseNotesUrl) { $ReleaseNotesUrl } else { $null })
    rollback = [ordered]@{
        policy = $rollbackPolicy
        maxCachedPackages = $MaxCachedPackages
        healthGraceMinutes = $HealthGraceMinutes
    }
    signatureAlgorithm = "RSA-SHA256-PKCS1"
    signatureBase64 = [Convert]::ToBase64String($signature)
}

$manifest | ConvertTo-Json -Depth 6 | Set-Content -Path $manifestPath -Encoding UTF8

Write-Host "Canal preparado e assinado." -ForegroundColor Green
Write-Host "Setup: $packageCopy"
Write-Host "Manifesto: $manifestPath"
Write-Host "Chave pública: $publicKeyPath"
Write-Host "SHA-256: $sha256"
Write-Host "Fingerprint da chave publica: $actualPublicKeySha256"
Write-Warning "A chave PRIVADA não foi copiada. Não a armazene no Drive nem no GitHub."
