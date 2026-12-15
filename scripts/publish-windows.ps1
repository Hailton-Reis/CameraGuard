param(
    [string]$FfmpegExe = $env:CAMERAGUARD_FFMPEG,
    [string]$Version = "0.16.0"
)
$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Set-Location $Root

$SdkVersion = "8.0.425"
$LocalBase = if ($env:CAMERAGUARD_LOCAL_ROOT) {
    $env:CAMERAGUARD_LOCAL_ROOT
} elseif ($env:LOCALAPPDATA) {
    Join-Path $env:LOCALAPPDATA "CameraGuard\Gate1"
} else {
    Join-Path $env:TEMP "CameraGuard\Gate1"
}
$Workspace = if ($env:CAMERAGUARD_WORKSPACE) {
    $env:CAMERAGUARD_WORKSPACE
} else {
    Join-Path $LocalBase "workspace"
}
$LocalOut = Join-Path $LocalBase "publish-staging"
$Out = Join-Path $Root "publish"
$localDotnet = Join-Path $LocalBase "tools\dotnet\dotnet.exe"

function Get-PublishBuildNodes {
    $fromEnv = 0
    if ([int]::TryParse($env:CAMERAGUARD_BUILD_NODES, [ref]$fromEnv) -and $fromEnv -gt 0) { return $fromEnv }
    try {
        $memoryGB = [double](Get-CimInstance Win32_ComputerSystem -ErrorAction Stop).TotalPhysicalMemory / 1GB
        if ($memoryGB -le 6) { return 1 }
        if ($memoryGB -le 12) { return [Math]::Min(2, [Environment]::ProcessorCount) }
        return [Math]::Max(1, [Math]::Min(4, [Environment]::ProcessorCount))
    } catch {
        # Se WMI/CIM falhar, prefira o lado conservador: build é uma tarefa burst e
        # nunca deve disputar toda a RAM com o Google Drive/Windows no notebook alvo.
        return [Math]::Max(1, [Math]::Min(2, [Environment]::ProcessorCount))
    }
}

function Test-ExactSdk([string]$DotnetExe) {
    if (-not $DotnetExe -or -not (Test-Path $DotnetExe -PathType Leaf)) { return $false }
    try {
        $sdks = @(& $DotnetExe --list-sdks 2>$null)
        return [bool]($sdks | Where-Object { $_ -match "^$([regex]::Escape($SdkVersion))\s" } | Select-Object -First 1)
    } catch {
        return $false
    }
}

function Assert-CameraGuardClosed([string]$Stage) {
    $running = @(Get-Process -Name "CameraGuard" -ErrorAction SilentlyContinue)
    if ($running.Count -eq 0) { return }

    $pids = ($running | ForEach-Object { $_.Id }) -join ", "
    throw "CameraGuard ainda está aberto (PID(s): $pids) durante $Stage. A release local já pode ter sido gerada, mas .\publish não será substituído enquanto o aplicativo estiver em uso. Feche-o pela bandeja > Sair e execute 00_BUILD_E_VALIDAR.cmd novamente."
}

function Get-NormalizedFullPath([string]$Path) {
    try { return [IO.Path]::GetFullPath($Path).TrimEnd('\').ToLowerInvariant() }
    catch { return $Path.TrimEnd('\').ToLowerInvariant() }
}

function Stop-BundledFfmpegForReplacement([string]$BundledExecutable) {
    if (-not (Test-Path $BundledExecutable -PathType Leaf)) { return $true }

    $expected = Get-NormalizedFullPath $BundledExecutable
    $orphans = @()
    foreach ($proc in @(Get-Process -Name 'ffmpeg' -ErrorAction SilentlyContinue)) {
        try {
            if ((Get-NormalizedFullPath $proc.Path) -eq $expected) { $orphans += $proc }
        } catch { }
    }
    if ($orphans.Count -eq 0) { return $true }

    $pids = ($orphans | ForEach-Object { $_.Id }) -join ', '
    Write-Warning "FFmpeg da release anterior precisa ser substituído e ainda está ativo (PID(s): $pids). Encerrando somente esses processos."
    foreach ($proc in $orphans) {
        try { Stop-Process -Id $proc.Id -Force -ErrorAction Stop } catch { }
    }

    $deadline = [DateTime]::UtcNow.AddSeconds(2)
    while ([DateTime]::UtcNow -lt $deadline) {
        $alive = @($orphans | Where-Object { Get-Process -Id $_.Id -ErrorAction SilentlyContinue })
        if ($alive.Count -eq 0) { return $true }
        Start-Sleep -Milliseconds 150
    }

    # Alguns drivers/processos filhos podem ignorar a primeira tentativa. Escala apenas para
    # os PIDs cujo executável já foi confirmado como o ffmpeg.exe desta própria release.
    $taskkill = Get-Command taskkill.exe -ErrorAction SilentlyContinue
    if ($taskkill) {
        foreach ($proc in $orphans) {
            if (Get-Process -Id $proc.Id -ErrorAction SilentlyContinue) {
                try { & $taskkill.Source /PID $proc.Id /T /F 2>$null | Out-Null } catch { }
            }
        }
        Start-Sleep -Milliseconds 500
    }

    $alive = @($orphans | Where-Object { Get-Process -Id $_.Id -ErrorAction SilentlyContinue })
    if ($alive.Count -eq 0) { return $true }

    $alivePids = ($alive | ForEach-Object { $_.Id }) -join ', '
    Write-Warning "FFmpeg da release anterior continua ativo (PID(s): $alivePids). A cópia será tentada mesmo assim; se o arquivo estiver bloqueado, o Gate encerrará com erro claro."
    return $false
}

function Get-FileSha256([string]$Path) {
    return (Get-FileHash -Path $Path -Algorithm SHA256 -ErrorAction Stop).Hash
}

function Test-FilesIdentical([string]$Source,[string]$Destination) {
    if (-not (Test-Path $Destination -PathType Leaf)) { return $false }
    try {
        $srcInfo = Get-Item $Source -ErrorAction Stop
        $dstInfo = Get-Item $Destination -ErrorAction Stop
        return $srcInfo.Length -eq $dstInfo.Length -and (Get-FileSha256 $Source) -eq (Get-FileSha256 $Destination)
    } catch {
        return $false
    }
}

function Copy-ReleaseFileWithRetry([string]$Source,[string]$Destination) {
    $destinationDirectory = Split-Path -Parent $Destination
    New-Item -ItemType Directory -Force -Path $destinationDirectory | Out-Null

    # Regra mais importante do Gate 3: se o binário é idêntico, não toque nele. Isso
    # permite promover uma release nova mesmo que o ffmpeg.exe antigo esteja executando,
    # desde que os bytes do FFmpeg não tenham mudado.
    if (Test-FilesIdentical $Source $Destination) {
        return 'unchanged'
    }

    $bundledFfmpeg = Get-NormalizedFullPath (Join-Path $Out 'ffmpeg\ffmpeg.exe')
    $isBundledFfmpeg = (Get-NormalizedFullPath $Destination) -eq $bundledFfmpeg
    $cleanupAttempted = $false
    $lastError = $null

    for ($attempt = 1; $attempt -le 7; $attempt++) {
        try {
            Copy-Item $Source $Destination -Force -ErrorAction Stop
            return 'copied'
        } catch {
            $lastError = $_

            # Só tente encerrar FFmpeg se a substituição desse arquivo for realmente necessária
            # e a primeira cópia falhar. Nunca mate um processo apenas para promover bytes iguais.
            if ($isBundledFfmpeg -and -not $cleanupAttempted) {
                $cleanupAttempted = $true
                [void](Stop-BundledFfmpegForReplacement $Destination)
            }

            if ($attempt -lt 7) { Start-Sleep -Milliseconds (300 * $attempt) }
        }
    }
    throw "Falha ao atualizar '$Destination' após 7 tentativas. Erro: $($lastError.Exception.Message)"
}

function Sync-ReleaseDirectory([string]$Source,[string]$Destination) {
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    $sourceRoot = (Get-Item $Source -ErrorAction Stop).FullName.TrimEnd('\')
    $destinationRoot = (Get-Item $Destination -ErrorAction Stop).FullName.TrimEnd('\')
    $expected = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $copied = 0
    $unchanged = 0

    foreach ($sourceFile in @(Get-ChildItem $sourceRoot -Recurse -File -Force)) {
        $relative = $sourceFile.FullName.Substring($sourceRoot.Length).TrimStart('\')
        [void]$expected.Add($relative)
        $destinationFile = Join-Path $destinationRoot $relative
        $result = Copy-ReleaseFileWithRetry $sourceFile.FullName $destinationFile
        if ($result -eq 'copied') { $copied++ } else { $unchanged++ }
    }

    $stale = @()
    foreach ($destinationFile in @(Get-ChildItem $destinationRoot -Recurse -File -Force -ErrorAction SilentlyContinue)) {
        $relative = $destinationFile.FullName.Substring($destinationRoot.Length).TrimStart('\')
        if (-not $expected.Contains($relative)) { $stale += $destinationFile }
    }
    foreach ($file in $stale) {
        try { Remove-Item $file.FullName -Force -ErrorAction Stop }
        catch { throw "Release nova foi copiada, mas não foi possível remover arquivo obsoleto '$($file.FullName)'. Erro: $($_.Exception.Message)" }
    }

    @(Get-ChildItem $destinationRoot -Recurse -Directory -Force -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending) | ForEach-Object {
        try {
            if (@(Get-ChildItem $_.FullName -Force -ErrorAction Stop).Count -eq 0) {
                Remove-Item $_.FullName -Force -ErrorAction Stop
            }
        } catch { }
    }

    Write-Host "Sincronização da release: $copied arquivo(s) atualizado(s), $unchanged inalterado(s), $($stale.Count) obsoleto(s) removido(s)."
}

$candidates = New-Object System.Collections.Generic.List[string]
if ($env:CAMERAGUARD_DOTNET) { $candidates.Add($env:CAMERAGUARD_DOTNET) }
$candidates.Add($localDotnet)
$system = Get-Command dotnet -ErrorAction SilentlyContinue
if ($system) { $candidates.Add($system.Source) }

$dotnet = $null
foreach ($candidate in ($candidates | Select-Object -Unique)) {
    if (Test-ExactSdk $candidate) { $dotnet = $candidate; break }
}
if (-not $dotnet) {
    throw "SDK .NET $SdkVersion não encontrado fora da pasta sincronizada. Rode primeiro bootstrap-build-windows.ps1."
}
if (-not (Test-Path (Join-Path $Workspace "CameraGuard.App\CameraGuard.App.csproj") -PathType Leaf)) {
    throw "Workspace local não encontrado em $Workspace. Rode primeiro bootstrap-build-windows.ps1."
}

$env:CAMERAGUARD_DOTNET = $dotnet
$env:CAMERAGUARD_LOCAL_ROOT = $LocalBase
$env:CAMERAGUARD_WORKSPACE = $Workspace

Write-Host "Publish usando: $dotnet (SDK $SdkVersion)"
Write-Host "Publish staging local: $LocalOut"
$BuildNodes = Get-PublishBuildNodes
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:NUGET_XMLDOC_MODE = 'skip'
Write-Host "MSBuild nodes no publish: $BuildNodes"

if (Test-Path $LocalOut) { Remove-Item $LocalOut -Recurse -Force }
New-Item -ItemType Directory -Force -Path $LocalOut | Out-Null

$publishArgs = @(
    'publish', (Join-Path $Workspace "CameraGuard.App\CameraGuard.App.csproj"),
    '-c','Release','-r','win-x64','--self-contained','true','-o',$LocalOut,
    ("-m:{0}" -f $BuildNodes), '/nr:false'
)
# Em workstation forte, preserve os build servers/compilação compartilhada para não
# transformar uma otimização do notebook-alvo em penalidade para a máquina de desenvolvimento.
if ($BuildNodes -le 2) {
    $publishArgs += '--disable-build-servers'
    $publishArgs += '-p:RestoreDisableParallel=true'
}
if ($BuildNodes -eq 1) { $publishArgs += '-p:UseSharedCompilation=false' }
& $dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "Publish falhou (exit $LASTEXITCODE)." }
try { & $dotnet build-server shutdown | Out-Null } catch { }

if (-not $FfmpegExe -or -not (Test-Path $FfmpegExe -PathType Leaf)) {
    throw "Publish C# concluído, mas FFmpeg não foi encontrado. Informe -FfmpegExe ou CAMERAGUARD_FFMPEG para formar uma release verificável."
}

$ff = Join-Path $LocalOut "ffmpeg"
New-Item -ItemType Directory -Force -Path $ff | Out-Null
Copy-Item $FfmpegExe (Join-Path $ff "ffmpeg.exe") -Force
Write-Host "FFmpeg copiado para o staging local."

$requireCodeSigning = $env:CAMERAGUARD_REQUIRE_CODESIGN -eq '1'
$codeSignReport = Join-Path $LocalOut "codesign-report.json"
& (Join-Path $PSScriptRoot "sign-artifacts.ps1") `
    -Path @((Join-Path $LocalOut "CameraGuard.exe")) `
    -ReportPath $codeSignReport `
    -RequireSigning:$requireCodeSigning
if ($LASTEXITCODE -ne 0) { throw "Code signing do CameraGuard.exe falhou (exit $LASTEXITCODE)." }

& (Join-Path $PSScriptRoot "verify-release.ps1") -PublishDir $LocalOut -Version $Version
if ($LASTEXITCODE -ne 0) { throw "verify-release falhou no staging local (exit $LASTEXITCODE)." }

# Só depois de build/publish/verify fecharem os handles, promova a release final.
# Não apagamos mais .\publish inteiro: arquivos idênticos são preservados. Isso evita
# reescrever o ffmpeg.exe (grande e frequentemente lido pelo Drive) sem necessidade.
# Se o FFmpeg for idêntico, ele é preservado mesmo se estiver aberto. Só tentamos encerrar
# o processo da própria release quando o arquivo realmente mudou e a substituição falhar.
Assert-CameraGuardClosed "a promoção da release final"
try {
    Sync-ReleaseDirectory $LocalOut $Out
} catch {
    throw "A release local foi gerada e verificada, mas a promoção incremental para '$Out' falhou. Se o erro citar um arquivo em uso, feche o processo correspondente; se for I/O transitório, aguarde a sincronização do Google Drive. Erro: $($_.Exception.Message)"
}

Write-Host "Publish verificável concluído localmente e sincronizado para $Out" -ForegroundColor Green
