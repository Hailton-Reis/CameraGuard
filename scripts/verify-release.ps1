param(

    [string]$PublishDir = (Join-Path $PSScriptRoot "..\publish"),

    [string]$Version = "0.16.0"

)

$ErrorActionPreference = "Stop"

$PublishDir = (Resolve-Path $PublishDir).Path

$required = @(

    "CameraGuard.exe",

    "schema_R008.sql",

    "ffmpeg\ffmpeg.exe"

)

foreach ($relative in $required) {

    $path = Join-Path $PublishDir $relative

    if (-not (Test-Path $path -PathType Leaf)) { throw "Arquivo obrigatório ausente: $relative" }

}

$codeSignReportPath = Join-Path $PublishDir "codesign-report.json"
try {
    $codeSignReport = Get-Content $codeSignReportPath -Raw -Encoding UTF8 | ConvertFrom-Json
} catch {
    throw "Relatório de code signing inválido: $($_.Exception.Message)"
}

$codeSignStatus = [string]$codeSignReport.status
$requireCodeSigning = $env:CAMERAGUARD_REQUIRE_CODESIGN -eq '1'
if ($codeSignStatus -notin @('SIGNED','SKIPPED')) {
    throw "Code signing reportou estado inválido para a release: $codeSignStatus"
}
if ($requireCodeSigning -and $codeSignStatus -ne 'SIGNED') {
    throw "Code signing é obrigatório nesta execução, mas a release está $codeSignStatus."
}

if ($codeSignStatus -eq 'SIGNED') {
    $exeSignature = Get-AuthenticodeSignature -FilePath (Join-Path $PublishDir "CameraGuard.exe")
    if ($exeSignature.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        throw "CameraGuard.exe possui relatório SIGNED, mas Authenticode não está válido: $($exeSignature.Status) / $($exeSignature.StatusMessage)"
    }
    Write-Host "Authenticode: CameraGuard.exe assinado e válido." -ForegroundColor Green
} else {
    Write-Warning "Authenticode: build interno sem assinatura. Não distribuir publicamente."
}



$ffmpeg = Join-Path $PublishDir "ffmpeg\ffmpeg.exe"

& $ffmpeg -hide_banner -version | Out-Null

if ($LASTEXITCODE -ne 0) { throw "FFmpeg embarcado não executou corretamente." }



$filters = (& $ffmpeg -hide_banner -filters 2>&1 | Out-String)

if ($filters -notmatch '(?m)\bdrawtext\b') { throw "FFmpeg sem filtro drawtext; timestamp CFTV não funcionará." }

$encoders = (& $ffmpeg -hide_banner -encoders 2>&1 | Out-String)

if ($encoders -notmatch '(libx264|libx265|h264_nvenc|hevc_nvenc|h264_qsv|hevc_qsv|h264_amf|hevc_amf)') {

    throw "FFmpeg sem encoder H.264/HEVC compatível com o CameraGuard."

}

$muxers = (& $ffmpeg -hide_banner -muxers 2>&1 | Out-String)

if ($muxers -notmatch '(?m)\bhls\b') { throw "FFmpeg sem muxer HLS." }



$manifestPath = Join-Path $PublishDir "release-manifest.json"



function Get-ReleaseFiles {

    Get-ChildItem $PublishDir -Recurse -File |

        Where-Object {

            $_.FullName -ne $manifestPath -and

            $_.Name -ne 'synthetic-smoke-result.json'

        } |

        Sort-Object FullName

}



function Assert-SafeRelativePath([string]$Relative) {

    if ([string]::IsNullOrWhiteSpace($Relative)) { throw "Manifesto contém caminho vazio." }

    if ([IO.Path]::IsPathRooted($Relative)) { throw "Manifesto contém caminho absoluto: $Relative" }

    $parts = $Relative -split '[\\/]'

    if ($parts -contains '..') { throw "Manifesto contém travessia de diretório: $Relative" }

}



function New-ReleaseManifest {

    $files = Get-ReleaseFiles | ForEach-Object {

        $hash = Get-FileHash $_.FullName -Algorithm SHA256

        [pscustomobject]@{

            path = ($_.FullName.Substring($PublishDir.Length) -replace '^[\\/]+','' -replace '\\','/')

            bytes = $_.Length

            sha256 = $hash.Hash.ToLowerInvariant()

        }

    }

    $manifest = [ordered]@{

        product = "CameraGuard"

        version = $Version

        runtime = "win-x64-self-contained"

        generatedAtUtc = [DateTimeOffset]::UtcNow.ToString("O")

        files = @($files)

    }

    $manifest | ConvertTo-Json -Depth 6 | Set-Content -Encoding UTF8 $manifestPath

    Write-Host "Release verificada e manifesto criado: $manifestPath" -ForegroundColor Green

}



function Test-ExistingReleaseManifest {

    $manifest = Get-Content $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json

    $errors = New-Object System.Collections.Generic.List[string]



    if ([string]$manifest.product -ne 'CameraGuard') { $errors.Add("produto divergente: $($manifest.product)") }

    if ([string]$manifest.version -ne $Version) { $errors.Add("versão divergente: $($manifest.version), esperado $Version") }

    if ([string]$manifest.runtime -ne 'win-x64-self-contained') { $errors.Add("runtime divergente: $($manifest.runtime)") }



    $declared = @{}

    foreach ($entry in @($manifest.files)) {

        $relative = [string]$entry.path

        try { Assert-SafeRelativePath $relative } catch { $errors.Add($_.Exception.Message); continue }

        $declared[($relative -replace '\\','/').ToLowerInvariant()] = $true

        $native = $relative.Replace('/', [IO.Path]::DirectorySeparatorChar)

        $full = Join-Path $PublishDir $native

        if (-not (Test-Path $full -PathType Leaf)) { $errors.Add("ausente: $relative"); continue }

        $item = Get-Item $full

        if ([int64]$entry.bytes -ne [int64]$item.Length) { $errors.Add("tamanho divergente: $relative"); continue }

        $actualHash = (Get-FileHash $full -Algorithm SHA256).Hash.ToLowerInvariant()

        if ($actualHash -ne ([string]$entry.sha256).ToLowerInvariant()) { $errors.Add("sha256 divergente: $relative") }

    }



    foreach ($item in Get-ReleaseFiles) {

        $relative = ($item.FullName.Substring($PublishDir.Length) -replace '^[\\/]+','' -replace '\\','/')

        if (-not $declared.ContainsKey($relative.ToLowerInvariant())) { $errors.Add("arquivo não declarado no manifesto: $relative") }

    }



    if ($errors.Count) { throw "Integridade da release falhou: $($errors -join '; ')" }

    Write-Host "Release verificada contra manifesto existente: $manifestPath" -ForegroundColor Green

}



if (Test-Path $manifestPath -PathType Leaf) {

    Test-ExistingReleaseManifest

} else {

    New-ReleaseManifest

}

