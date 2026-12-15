@echo off
setlocal EnableExtensions
set "SCRIPT_DIR=%~dp0"
set "PS1=%SCRIPT_DIR%run_cameraguard_full_validation.ps1"
for %%I in ("%SCRIPT_DIR%..") do set "REPO_ROOT=%%~fI"
if not exist "%PS1%" (
  echo [ERRO] Runner PowerShell nao encontrado: "%PS1%"
  exit /b 2
)
if not exist "%REPO_ROOT%\scripts" (
  echo [ERRO] Raiz do projeto invalida: "%REPO_ROOT%"
  exit /b 2
)
echo ============================================================
echo  CAMERAGUARD - VALIDACAO COMPLETA WINDOWS
echo  Projeto: "%REPO_ROOT%"
echo  Build + publish + UI + gravacao curta + diagnostico + evidencias
echo  Evidencias: artifacts\windows-full-validation\
echo ============================================================
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%PS1%" -RepoRoot "%REPO_ROOT%" %*
set "RC=%ERRORLEVEL%"
echo.
echo ============================================================
echo  Finalizado. Exit code: %RC%
echo  Depois diga ao ChatGPT apenas: ja rodei
echo ============================================================
if not "%CAMERAGUARD_VALIDATION_NO_PAUSE%"=="1" pause
exit /b %RC%
