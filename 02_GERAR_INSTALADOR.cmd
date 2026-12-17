@echo off
setlocal
cd /d "%~dp0"
title CameraGuard R016 - Instalador

echo ============================================================
echo CameraGuard R016 - GERAR INSTALADOR
echo ============================================================
echo.
echo Dependencias: se o Inno Setup 6 nao estiver instalado, o script tentara instala-lo automaticamente via winget.
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\build-installer.ps1" -Version "0.16.0" -PublishDir "%~dp0publish" -InstallMissingTools
if errorlevel 1 (
  echo.
  echo Nao foi possivel gerar o instalador. Veja a mensagem acima.
  pause
  exit /b 1
)

echo.
echo Instalador criado em .\installer-output
echo Relatorio de assinatura: .\installer-output\codesign-installer-report.json
echo Hash/metadata: .\installer-output\installer-release.json
echo Politica de instalacao: .\installer-output\installer-policy.json
if not "%CAMERAGUARD_REQUIRE_CODESIGN%"=="1" echo OBS: build interno pode ficar sem assinatura; para release publica use CAMERAGUARD_REQUIRE_CODESIGN=1.
pause
