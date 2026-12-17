$ErrorActionPreference = "Stop"


$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)


Set-Location $Root






$SdkVersion = "8.0.425"


$LocalBase = if ($env:LOCALAPPDATA) {


    Join-Path $env:LOCALAPPDATA "CameraGuard\Gate1"


} else {


    Join-Path $env:TEMP "CameraGuard\Gate1"


}


$Tools = Join-Path $LocalBase "tools"


$DotnetDir = Join-Path $Tools "dotnet"


$LocalDotnet = Join-Path $DotnetDir "dotnet.exe"


$Installer = Join-Path $Tools "dotnet-install.ps1"


$SelectionFile = Join-Path $Tools "dotnet-selected.txt"


$Workspace = Join-Path $LocalBase "workspace"






function Get-BuildResourcePolicy {
    $memoryGB = 0.0
    try {
        $memoryGB = [math]::Round(([double](Get-CimInstance Win32_ComputerSystem -ErrorAction Stop).TotalPhysicalMemory / 1GB), 2)
    } catch { }
    $logical = [Math]::Max(1, [Environment]::ProcessorCount)
    $nodes = if ($memoryGB -gt 0 -and $memoryGB -le 6) { 1 }
             elseif ($memoryGB -gt 0 -and $memoryGB -le 12) { [Math]::Min(2, $logical) }
             elseif ($memoryGB -gt 0) { [Math]::Min(4, $logical) }
             else { [Math]::Min(2, $logical) }
    [pscustomobject]@{ MemoryGB=$memoryGB; Nodes=[Math]::Max(1,$nodes); LowMemory=($memoryGB -gt 0 -and $memoryGB -le 6) }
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






function Get-PinnedDotnet {


    # Never use the SDK stored under the synced source tree: CreateAppHost can


    # memory-map files while Google Drive is also touching them.


    if (Test-ExactSdk $LocalDotnet) { return $LocalDotnet }






    $system = Get-Command dotnet -ErrorAction SilentlyContinue


    if ($system -and (Test-ExactSdk $system.Source)) { return $system.Source }






    New-Item -ItemType Directory -Force -Path $Tools | Out-Null


    if (-not (Test-Path $Installer -PathType Leaf)) {


        Write-Host "Baixando instalador oficial do SDK .NET para cache local..."


        Invoke-WebRequest -UseBasicParsing "https://dot.net/v1/dotnet-install.ps1" -OutFile $Installer


    }






    Write-Host "Instalando SDK .NET $SdkVersion em cache local fora do Google Drive..."


    $installOutput = @(& powershell -NoProfile -ExecutionPolicy Bypass -File $Installer -Version $SdkVersion -InstallDir $DotnetDir -NoPath 2>&1)


    $installExitCode = $LASTEXITCODE


    foreach ($line in $installOutput) { Write-Host $line }


    if ($installExitCode -ne 0) { throw "Instalação local do SDK .NET falhou (exit $installExitCode)." }


    if (-not (Test-ExactSdk $LocalDotnet)) { throw "SDK .NET $SdkVersion não ficou disponível em $LocalDotnet." }


    return $LocalDotnet


}






function Invoke-DotnetLogged([string[]]$Arguments) {
    # Não acumule toda a saída do MSBuild em um array: em notebook de pouca RAM
    # o próprio wrapper do Gate deve permanecer praticamente constante em memória.
    & $Dotnet @Arguments 2>&1 | ForEach-Object {
        $text = [string]$_
        Write-Host $text
        if ($env:CAMERAGUARD_NATIVE_BUILD_LOG) {
            Add-Content -Path $env:CAMERAGUARD_NATIVE_BUILD_LOG -Value $text -Encoding UTF8
        }
    }
    return $LASTEXITCODE
}






function Reset-LocalWorkspace {


    if (Test-Path $Workspace) { Remove-Item $Workspace -Recurse -Force }


    New-Item -ItemType Directory -Force -Path $Workspace | Out-Null






    foreach ($fileName in @("CameraGuard.sln","Directory.Build.props","global.json","source-manifest.json")) {


        $source = Join-Path $Root $fileName


        if (-not (Test-Path $source -PathType Leaf)) { throw "Arquivo de build ausente: $source" }


        Copy-Item $source (Join-Path $Workspace $fileName) -Force


    }






    foreach ($projectDir in @("CameraGuard.App","CameraGuard.Core","CameraGuard.Infrastructure","CameraGuard.Recording")) {


        $sourceDir = Join-Path $Root $projectDir


        if (-not (Test-Path $sourceDir -PathType Container)) { throw "Diretório de projeto ausente: $sourceDir" }






        Get-ChildItem $sourceDir -Recurse -File |


            Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } |


            ForEach-Object {


                $relative = $_.FullName.Substring($Root.Length + 1)


                $destination = Join-Path $Workspace $relative


                $destinationDir = Split-Path -Parent $destination


                New-Item -ItemType Directory -Force -Path $destinationDir | Out-Null


                Copy-Item $_.FullName $destination -Force


            }


    }


}






$Dotnet = Get-PinnedDotnet


$env:CAMERAGUARD_DOTNET = $Dotnet


$env:CAMERAGUARD_LOCAL_ROOT = $LocalBase


$env:CAMERAGUARD_WORKSPACE = $Workspace






New-Item -ItemType Directory -Force -Path $Tools | Out-Null


Set-Content -Path $SelectionFile -Value $Dotnet -Encoding UTF8






Write-Host "SDK fixado: $SdkVersion"


Write-Host "dotnet selecionado: $Dotnet"


Write-Host "Workspace local: $Workspace"


& $Dotnet --info


if ($LASTEXITCODE -ne 0) { throw "dotnet --info falhou." }






Write-Host "Preparando cópia de build fora da pasta sincronizada..."
$BuildPolicy = Get-BuildResourcePolicy
$env:CAMERAGUARD_BUILD_NODES = [string]$BuildPolicy.Nodes
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:NUGET_XMLDOC_MODE = 'skip'
Write-Host ("Política de build: RAM={0} GB; MSBuild nodes={1}; low-memory={2}" -f $BuildPolicy.MemoryGB,$BuildPolicy.Nodes,$BuildPolicy.LowMemory)

# Não herde VBCSCompiler/MSBuild server de uma compilação anterior. Em máquinas
# pequenas esses processos persistentes podem consumir dezenas/centenas de MB.
try { & $Dotnet build-server shutdown | Out-Null } catch { }

Reset-LocalWorkspace






$restoreArgs = @('restore', (Join-Path $Workspace "CameraGuard.sln"))
if ($BuildPolicy.Nodes -le 2) { $restoreArgs += '--disable-parallel' }
if ($BuildPolicy.LowMemory) { $restoreArgs += '--disable-build-servers' }
$restoreExit = Invoke-DotnetLogged $restoreArgs


if ($restoreExit -ne 0) { throw "Restore falhou (exit $restoreExit)." }






$buildArgs = @('build', (Join-Path $Workspace "CameraGuard.sln"), '-c', 'Release', '--no-restore', ("-m:{0}" -f $BuildPolicy.Nodes), '/nr:false')
if ($BuildPolicy.LowMemory) { $buildArgs += '-p:UseSharedCompilation=false' }
$buildExit = Invoke-DotnetLogged $buildArgs


if ($buildExit -ne 0) { throw "Build falhou (exit $buildExit)." }
try { & $Dotnet build-server shutdown | Out-Null } catch { }






Write-Host "BUILD CONCLUÍDO com SDK $SdkVersion em workspace local." -ForegroundColor Green