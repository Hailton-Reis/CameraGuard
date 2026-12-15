@echo off
setlocal
cd /d "%~dp0"
title CameraGuard R016 - Validacao Integrada

echo ============================================================
echo CameraGuard R016 - RESUMIR TESTE INTEGRADO
echo ============================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\integrated-validation-report.ps1" -ProjectRoot "%~dp0"
set EXITCODE=%ERRORLEVEL%
echo.
if %EXITCODE% EQU 0 (
  echo Relatorio integrado gerado.
) else (
  echo O agregador encontrou uma falha objetiva. Consulte o relatorio.
)
echo .\artifacts\integrated-validation\latest-integrated-validation.md
echo .\artifacts\integrated-validation\latest-integrated-validation.json
pause
exit /b %EXITCODE%
