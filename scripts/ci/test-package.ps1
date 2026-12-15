param(
    [Parameter(Mandatory)][string]$PublishDir,
    [Parameter(Mandatory)][string]$ArtifactDir,
    [Parameter(Mandatory)][string]$Commit
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$properties = ([xml](Get-Content (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup
$version = $properties.Version
$releaseVersion = $properties.InformationalVersion
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $Commit -notmatch '^[0-9a-f]{40}$') {
    throw 'Invalid product version or commit.'
}

$archive = Join-Path $env:RUNNER_TEMP 'ffmpeg-8.0.1.zip'
$ffmpegUrl = 'https://github.com/GyanD/codexffmpeg/releases/download/8.0.1/ffmpeg-8.0.1-essentials_build.zip'
Invoke-WebRequest -Uri $ffmpegUrl -OutFile $archive
if ((Get-FileHash $archive).Hash -ne 'e2aaeaa0fdbc397d4794828086424d4aaa2102cef1fb6874f6ffd29c0b88b673') {
    throw 'FFmpeg archive digest does not match.'
}
$unpacked = Join-Path $env:RUNNER_TEMP 'ffmpeg-unpacked'
Expand-Archive -LiteralPath $archive -DestinationPath $unpacked
$ffmpegBin = Join-Path $PublishDir 'ffmpeg'
New-Item -ItemType Directory -Path $ffmpegBin | Out-Null
$ffmpegRoot = Join-Path $unpacked 'ffmpeg-8.0.1-essentials_build'
Copy-Item (Join-Path $ffmpegRoot 'bin/ffmpeg.exe') $ffmpegBin
Copy-Item (Join-Path $ffmpegRoot 'LICENSE') $ffmpegBin
New-Item -ItemType Directory -Path $ArtifactDir | Out-Null

$iscc = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'
if (-not (Test-Path -LiteralPath $iscc)) {
    & choco install innosetup --yes --no-progress
    if ($LASTEXITCODE -ne 0) { throw 'Inno Setup installation failed.' }
}
$setupRecipe = Join-Path $repo 'installer/CameraGuard.iss'
& $iscc "/DPublishDir=$PublishDir" "/DMyAppVersion=$version" "/O$ArtifactDir" $setupRecipe
if ($LASTEXITCODE -ne 0) { throw 'Setup compilation failed.' }
$setup = Get-Item -LiteralPath (Join-Path $ArtifactDir "CameraGuard-Setup-$version-win-x64.exe")
$installDir = Join-Path $env:RUNNER_TEMP 'CameraGuard-clean-install'
$testData = Join-Path $env:LOCALAPPDATA 'CameraGuard/ci-data-fixture.txt'
New-Item -ItemType Directory -Path (Split-Path $testData) -Force | Out-Null
Set-Content -LiteralPath $testData -Value 'CameraGuard CI test data'
$dataHash = (Get-FileHash -LiteralPath $testData).Hash
function Invoke-CheckedProcess([string]$Path, [string]$Arguments) {
    $process = Start-Process -FilePath $Path -ArgumentList $Arguments -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "$Path exited with code $($process.ExitCode)." }
}
Invoke-CheckedProcess $setup.FullName ('/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP- /DIR="' + $installDir + '"')
foreach ($file in @('CameraGuard.exe', 'CameraGuard.dll', 'schema_R008.sql', 'ffmpeg/ffmpeg.exe')) {
    $expected = (Get-FileHash -LiteralPath (Join-Path $PublishDir $file)).Hash
    if ((Get-FileHash -LiteralPath (Join-Path $installDir $file)).Hash -ne $expected) {
        throw "Installed file differs from build: $file"
    }
}
$installedApp = Join-Path $installDir 'CameraGuard.exe'
Invoke-CheckedProcess $installedApp '--check-installed-package'
& (Join-Path $repo 'scripts/synthetic-smoke-test.ps1') -PublishDir $PublishDir -DurationSeconds 12 -FragmentSeconds 2 -InstalledApp $installedApp
$smokeReport = Join-Path $PublishDir 'synthetic-smoke-result.json'
$smoke = Get-Content -LiteralPath $smokeReport -Raw | ConvertFrom-Json
if ($smoke.status -ne 'PASS' -or $smoke.playbackExport -ne 'PASS') {
    throw 'Synthetic playback and A–B export report did not pass.'
}
Move-Item -LiteralPath $smokeReport -Destination $ArtifactDir
Invoke-CheckedProcess (Join-Path $installDir 'unins000.exe') '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART'
if ((Test-Path (Join-Path $installDir 'CameraGuard.exe')) -or
    (Get-FileHash -LiteralPath $testData).Hash -ne $dataHash) {
    throw 'Uninstall did not remove the application or preserve the data fixture.'
}

[ordered]@{
    version = [string]$version
    releaseVersion = [string]$releaseVersion
    commit = $Commit
    name = $setup.Name
    size = $setup.Length
    sha256 = (Get-FileHash -LiteralPath $setup.FullName).Hash.ToLowerInvariant()
    authenticode = (Get-AuthenticodeSignature -LiteralPath $setup.FullName).Status.ToString()
    checks = @('synthetic-hls', 'installed-playback-export', 'clean-install', 'sqlite-schema', 'bundled-ffmpeg', 'uninstall-preserves-data')
} | ConvertTo-Json | Set-Content (Join-Path $ArtifactDir 'setup-manifest.json') -Encoding utf8
