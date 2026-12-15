param(
    [Parameter(Mandatory = $true)]
    [string[]]$Path,
    [string]$ReportPath,
    [switch]$RequireSigning
)
$ErrorActionPreference = 'Stop'


$started = [DateTimeOffset]::UtcNow
$targets = @($Path | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
if ($targets.Count -eq 0) { throw 'Nenhum artefato foi informado para assinatura.' }


if ([string]::IsNullOrWhiteSpace($ReportPath)) {
    $ReportPath = Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($targets[0]))) 'codesign-report.json'
}
$reportDir = Split-Path -Parent $ReportPath
if ($reportDir) { New-Item -ItemType Directory -Force -Path $reportDir | Out-Null }


function Write-CodeSignReport(
    [string]$Status,
    [string]$Mode,
    [string]$Message,
    [object[]]$Artifacts,
    [string]$SignToolPath = $null,
    [string]$TimestampUrl = $null
) {
    $safeTimestamp = if ($TimestampUrl) {
        try {
            $u = [Uri]$TimestampUrl
            if ($u.IsAbsoluteUri) { "$($u.Scheme)://$($u.Host)$($u.AbsolutePath)" } else { $null }
        } catch { $null }
    } else { $null }


    $report = [ordered]@{
        product = 'CameraGuard'
        patch = 'R016.13'
        status = $Status
        signingMode = $Mode
        required = [bool]$RequireSigning
        automaticCertificateProvisioning = $false
        startedAtUtc = $started.ToString('O')
        finishedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
        timestampUrl = $safeTimestamp
        signTool = $(if ($SignToolPath) { Split-Path -Leaf $SignToolPath } else { $null })
        message = $Message
        artifacts = @($Artifacts)
    }
    $report | ConvertTo-Json -Depth 7 | Set-Content -Encoding UTF8 $ReportPath
}


function Resolve-SignTool {
    if ($env:CAMERAGUARD_SIGNTOOL -and (Test-Path $env:CAMERAGUARD_SIGNTOOL -PathType Leaf)) {
        return (Resolve-Path $env:CAMERAGUARD_SIGNTOOL).Path
    }


    $command = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($command) { return $command.Source }


    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kitsRoot -PathType Container) {
        $versions = @(Get-ChildItem $kitsRoot -Directory -ErrorAction SilentlyContinue |
            Sort-Object Name -Descending)
        foreach ($version in $versions) {
            foreach ($arch in @('x64','x86')) {
                $candidate = Join-Path $version.FullName "$arch\signtool.exe"
                if (Test-Path $candidate -PathType Leaf) { return $candidate }
            }
        }
    }


    return $null
}


function Get-SigningMode {
    $thumbprint = ([string]$env:CAMERAGUARD_CODESIGN_CERT_THUMBPRINT).Trim().Replace(' ','')
    $pfxPath = $env:CAMERAGUARD_CODESIGN_PFX_PATH
    if ($thumbprint -and $pfxPath) {
        throw 'Configure somente um método de assinatura: thumbprint OU PFX.'
    }
    if ($thumbprint) { return 'certificate-store' }
    if ($pfxPath) { return 'pfx' }
    return 'not-configured'
}


$artifacts = New-Object System.Collections.Generic.List[object]
try {
    foreach ($target in $targets) {
        $full = [IO.Path]::GetFullPath($target)
        if (-not (Test-Path $full -PathType Leaf)) { throw "Artefato para assinatura não encontrado: $full" }
    }


    $mode = Get-SigningMode
    if ($mode -eq 'not-configured') {
        foreach ($target in $targets) {
            $full = [IO.Path]::GetFullPath($target)
            $artifacts.Add([ordered]@{
                path = Split-Path -Leaf $full
                status = 'SKIPPED'
                sha256 = (Get-FileHash $full -Algorithm SHA256).Hash.ToLowerInvariant()
                bytes = (Get-Item $full).Length
                signerSubject = $null
                signerThumbprint = $null
            })
        }
        Write-CodeSignReport 'SKIPPED' $mode 'Nenhum certificado de code signing foi configurado; build interno permitido, distribuição pública não.' $artifacts
        if ($RequireSigning) {
            throw 'Code signing é obrigatório nesta execução, mas nenhum certificado foi configurado.'
        }
        Write-Host "Code signing: SKIPPED (build interno). Relatório: $ReportPath" -ForegroundColor Yellow
        return
    }


    $timestampUrl = $env:CAMERAGUARD_CODESIGN_TIMESTAMP_URL
    if ([string]::IsNullOrWhiteSpace($timestampUrl)) {
        throw 'CAMERAGUARD_CODESIGN_TIMESTAMP_URL não configurado. Uma release assinada deve usar timestamp RFC3161.'
    }
    $timestampUri = $null
    if (-not [Uri]::TryCreate($timestampUrl, [UriKind]::Absolute, [ref]$timestampUri) -or
        $timestampUri.Scheme -notin @('https','http') -or
        -not [string]::IsNullOrEmpty($timestampUri.UserInfo)) {
        throw 'CAMERAGUARD_CODESIGN_TIMESTAMP_URL deve ser HTTP/HTTPS absoluto e sem credenciais embutidas.'
    }


    $signTool = Resolve-SignTool
    if (-not $signTool) {
        throw 'signtool.exe não encontrado. Instale o Windows SDK ou configure CAMERAGUARD_SIGNTOOL.'
    }


    $thumbprint = ([string]$env:CAMERAGUARD_CODESIGN_CERT_THUMBPRINT).Trim().Replace(' ','')
    $pfxPath = $env:CAMERAGUARD_CODESIGN_PFX_PATH
    $pfxPassword = $env:CAMERAGUARD_CODESIGN_PFX_PASSWORD
    $storeScopeRaw = if ([string]::IsNullOrWhiteSpace($env:CAMERAGUARD_CODESIGN_STORE_SCOPE)) { 'user' } else { $env:CAMERAGUARD_CODESIGN_STORE_SCOPE.Trim() }
    $storeScope = $storeScopeRaw.ToLowerInvariant()


    if ($mode -eq 'certificate-store') {
        if ($thumbprint -notmatch '^[0-9A-Fa-f]{40}$') { throw 'Thumbprint de code signing inválido.' }
        if ($storeScope -notin @('user','machine')) { throw 'CAMERAGUARD_CODESIGN_STORE_SCOPE deve ser user ou machine.' }
    } else {
        if (-not (Test-Path $pfxPath -PathType Leaf)) { throw 'CAMERAGUARD_CODESIGN_PFX_PATH não aponta para um PFX existente.' }
        if ([string]::IsNullOrEmpty($pfxPassword)) { throw 'CAMERAGUARD_CODESIGN_PFX_PASSWORD é obrigatório quando PFX é usado.' }
    }


    foreach ($target in $targets) {
        $full = [IO.Path]::GetFullPath($target)
        $args = New-Object System.Collections.Generic.List[string]
        $args.Add('sign')
        $args.Add('/fd'); $args.Add('SHA256')
        $args.Add('/tr'); $args.Add($timestampUrl)
        $args.Add('/td'); $args.Add('SHA256')


        if ($mode -eq 'certificate-store') {
            $args.Add('/sha1'); $args.Add($thumbprint)
            if ($storeScope -eq 'machine') { $args.Add('/sm') }
        } else {
            $args.Add('/f'); $args.Add((Resolve-Path $pfxPath).Path)
            $args.Add('/p'); $args.Add($pfxPassword)
        }
        $args.Add($full)


        & $signTool @args
        if ($LASTEXITCODE -ne 0) { throw "signtool sign falhou para $full (exit $LASTEXITCODE)." }


        & $signTool verify /pa /all /v $full | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "signtool verify falhou para $full (exit $LASTEXITCODE)." }


        $auth = Get-AuthenticodeSignature -FilePath $full
        if ($auth.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
            throw "Get-AuthenticodeSignature não considerou a assinatura válida para ${full}: $($auth.Status) / $($auth.StatusMessage)"
        }


        $artifacts.Add([ordered]@{
            path = Split-Path -Leaf $full
            status = 'SIGNED'
            sha256 = (Get-FileHash $full -Algorithm SHA256).Hash.ToLowerInvariant()
            bytes = (Get-Item $full).Length
            signerSubject = $auth.SignerCertificate.Subject
            signerThumbprint = $auth.SignerCertificate.Thumbprint
            timestampSubject = $(if ($auth.TimeStamperCertificate) { $auth.TimeStamperCertificate.Subject } else { $null })
        })
    }


    Write-CodeSignReport 'SIGNED' $mode 'Todos os artefatos foram assinados e verificados com Authenticode.' $artifacts $signTool $timestampUrl
    Write-Host "Code signing: SIGNED + VERIFIED. Relatório: $ReportPath" -ForegroundColor Green
}
catch {
    $message = $_.Exception.Message
    try { Write-CodeSignReport 'FAIL' $(try { Get-SigningMode } catch { 'configuration-error' }) $message $artifacts } catch { }
    throw
}