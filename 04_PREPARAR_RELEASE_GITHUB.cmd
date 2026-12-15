@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title CameraGuard R016.13 - Preparar Release GitHub

set "VERSION=0.16.0"
set "PATCH=R016.13"
set "REPO=Hailton-Reis/CameraGuard"
set "SETUP=%~dp0installer-output\CameraGuard-Setup-%VERSION%-win-x64.exe"
set "OUT=%~dp0artifacts\github-release"
set "STATUS=%OUT%\release-ready.txt"

if not exist "%OUT%" mkdir "%OUT%" >nul 2>&1

echo ============================================================
echo CameraGuard %PATCH% - PREPARAR RELEASE GITHUB
echo ============================================================
echo.

if not exist "%SETUP%" (
  >"%STATUS%" echo status=BLOCKED_SETUP_MISSING
  echo ERRO: instalador nao encontrado:
  echo %SETUP%
  echo Rode primeiro 02_GERAR_INSTALADOR.cmd.
  pause
  exit /b 1
)

set "SHA256="
for /f "usebackq delims=" %%H in (`powershell.exe -NoProfile -Command "(Get-FileHash -LiteralPath '%SETUP%' -Algorithm SHA256).Hash.ToLowerInvariant()"`) do set "SHA256=%%H"
if not defined SHA256 (
  >"%STATUS%" echo status=FAIL_HASH
  echo ERRO: nao foi possivel calcular o SHA-256 do Setup.
  pause
  exit /b 1
)

for %%F in ("%SETUP%") do set "BYTES=%%~zF"

>"%STATUS%" echo CameraGuard GitHub release readiness
>>"%STATUS%" echo status=PASS_READY_TO_PUBLISH
>>"%STATUS%" echo version=%VERSION%
>>"%STATUS%" echo patch=%PATCH%
>>"%STATUS%" echo repository=%REPO%
>>"%STATUS%" echo tag=v%VERSION%
>>"%STATUS%" echo asset=CameraGuard-Setup-%VERSION%-win-x64.exe
>>"%STATUS%" echo bytes=%BYTES%
>>"%STATUS%" echo sha256=%SHA256%
>>"%STATUS%" echo updater_source=GitHub Releases API
>>"%STATUS%" echo stable_json_required=no
>>"%STATUS%" echo private_key_required=no
>>"%STATUS%" echo publish_attempted=no

echo Setup pronto para uma GitHub Release.
echo.
echo Repositorio: %REPO%
echo Tag: v%VERSION%
echo Asset: CameraGuard-Setup-%VERSION%-win-x64.exe
echo SHA-256: %SHA256%
echo.
echo O atualizador do CameraGuard consulta diretamente a ultima Release do GitHub.
echo Nao ha stable.json, chave privada ou assinatura RSA do canal.
echo Este comando NAO publica nada; ele apenas valida o Setup e deixa o status em:
echo   %STATUS%
echo.
pause
