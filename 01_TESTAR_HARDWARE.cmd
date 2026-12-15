@echo off
setlocal
cd /d "%~dp0"
title CameraGuard R016.13 - Validacao fisica e adaptativa

echo ============================================================
echo CameraGuard R016.13 - TESTE FISICO + METRICAS ADAPTATIVAS
echo ============================================================
echo.
if not exist "%~dp0publish\CameraGuard.exe" (
  echo ERRO: publish\CameraGuard.exe nao existe.
  echo Rode primeiro 00_BUILD_E_VALIDAR.cmd
  pause
  exit /b 1
)

echo A pasta de gravacao sera detectada automaticamente pelo config.json.
echo Se quiser substituir, informe abaixo. Caso contrario, apenas ENTER.
set /p "RECORDING_ROOT=Pasta raiz alternativa: "
if "%RECORDING_ROOT%"=="" (
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\hardware-validation.ps1" -PublishDir "%~dp0publish" -MetricsMinutes 30
) else (
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\hardware-validation.ps1" -PublishDir "%~dp0publish" -RecordingRoot "%RECORDING_ROOT%" -MetricsMinutes 30
)
if errorlevel 1 (
  echo.
  echo A validacao encontrou uma falha. Preserve os relatorios gerados.
  pause
  exit /b 1
)

echo.
echo Validacao guiada concluida.
echo Agora rode 03_RESUMIR_TESTE_INTEGRADO.cmd.
pause
