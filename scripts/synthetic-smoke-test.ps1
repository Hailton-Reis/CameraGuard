param(
  [string]$PublishDir = "$(Join-Path $PSScriptRoot '..\publish')",
  [int]$DurationSeconds = 120,
  [int]$FragmentSeconds = 10
)
$ErrorActionPreference = 'Stop'
$ffmpeg = Join-Path $PublishDir 'ffmpeg\ffmpeg.exe'
if (!(Test-Path $ffmpeg)) { throw "ffmpeg.exe não encontrado em $ffmpeg" }
$work = Join-Path $env:TEMP ("CameraGuard-Smoke-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$previousLocation = Get-Location
try {
  # Execute o HLS dentro da pasta temporária e use nomes relativos.
  # Isso evita que o manifest grave/consuma caminhos absolutos do Windows
  # (drive letter + backslashes), que podem divergir do local dos .m4s.
  Set-Location $work
  $manifestName = 'epoch.m3u8'
  $segmentPattern = 'seg_%06d.m4s'
  & $ffmpeg -hide_banner -loglevel error -y `
    -f lavfi -i 'testsrc2=size=320x180:rate=10' `
    -f lavfi -i 'sine=frequency=800:sample_rate=16000' `
    -t $DurationSeconds -shortest `
    -c:v libx264 -preset ultrafast -crf 32 -pix_fmt yuv420p `
    -g ($FragmentSeconds*10) -keyint_min ($FragmentSeconds*10) -sc_threshold 0 `
    -force_key_frames "expr:gte(t,n_forced*$FragmentSeconds)" `
    -c:a aac -b:a 32k -ac 1 -ar 16000 `
    -hls_time $FragmentSeconds -hls_playlist_type event -hls_segment_type fmp4 `
    -hls_fmp4_init_filename 'init.mp4' -hls_segment_filename $segmentPattern `
    -hls_flags independent_segments+temp_file $manifestName
  if ($LASTEXITCODE -ne 0) { throw "Falha ao gerar HLS sintético." }

  $manifest = Join-Path $work $manifestName
  $init = Join-Path $work 'init.mp4'
  $segments = @(Get-ChildItem $work -Filter 'seg_*.m4s' -File)
  if (-not (Test-Path $manifest -PathType Leaf)) { throw "Manifest HLS sintético não foi criado." }
  if (-not (Test-Path $init -PathType Leaf)) { throw "init.mp4 sintético não foi criado." }
  if ($segments.Count -eq 0) {
    $files = @((Get-ChildItem $work -File | Select-Object -ExpandProperty Name)) -join ', '
    throw "Nenhum fragment .m4s foi finalizado. Arquivos presentes: $files"
  }

  & $ffmpeg -hide_banner -loglevel error -i $manifestName -f null -
  if ($LASTEXITCODE -ne 0) { throw "Falha ao decodificar o HLS sintético." }

  $count = $segments.Count
  $expectedMin = [Math]::Max(1, [Math]::Floor($DurationSeconds / $FragmentSeconds))
  if ($count -lt $expectedMin) { throw "Quantidade de fragments inesperada: $count" }
  [pscustomobject]@{ status='PASS'; durationSeconds=$DurationSeconds; fragmentSeconds=$FragmentSeconds; fragments=$count; generatedAt=(Get-Date).ToString('o') } |
    ConvertTo-Json | Set-Content (Join-Path $PublishDir 'synthetic-smoke-result.json') -Encoding UTF8
  Write-Host "CameraGuard synthetic smoke: PASS ($count fragments)" -ForegroundColor Green
}
finally {
  Set-Location $previousLocation
  Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
