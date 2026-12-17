# CameraGuard — SOLUCAO_R015

A R015 é o snapshot autocontido endurecido para a primeira validação física: todo o código-fonte necessário está dentro desta pasta. Não depende mais de links para `../CODIGO/R007`, `R009`, `R012` etc.

## Ordem recomendada no Windows

1. `scripts\prebuild-audit.ps1`
2. `scripts\bootstrap-build-windows.ps1`
3. `scripts\publish-windows.ps1 -FfmpegExe "C:\caminho\ffmpeg.exe"`
4. `scripts\verify-release.ps1`
5. `scripts\synthetic-smoke-test.ps1`
6. abrir `publish\CameraGuard.exe` e concluir o assistente inicial
7. usar **Testar sistema** no app
8. `scripts\hardware-validation.ps1 -RecordingRoot "D:\CameraGuard"`
9. `scripts\transition-report.ps1`
10. `scripts\validate-day.ps1 -Manifest "...\ASSISTIR_DIA_....m3u8"`
11. somente após os testes físicos, `scripts\build-installer.ps1`

## Dependências de build

- Windows x64.
- Internet no primeiro restore do NuGet (`Microsoft.Data.Sqlite`) e, caso necessário, para o bootstrap local do SDK .NET 8.0.425.
- FFmpeg Windows compatível fornecido por `-FfmpegExe` ou `CAMERAGUARD_FFMPEG` no publish.
- Inno Setup 6 apenas para gerar o instalador final.

## O que muda na R015

- mantém a solução autocontida introduzida na R014;
- corrige a coleta de métricas para medir **CameraGuard + processos FFmpeg filhos**, já que o encode pesado ocorre no `ffmpeg.exe`;
- separa CPU/RAM do app e do encoder e tenta medir GPU Engine também para os PIDs do FFmpeg;
- o teste físico encerra o coletor de métricas por arquivo-sinal quando a gravação é parada;
- adiciona `00_BUILD_E_VALIDAR.cmd`, `01_TESTAR_HARDWARE.cmd` e `02_GERAR_INSTALADOR.cmd` para reduzir erro operacional no notebook.
