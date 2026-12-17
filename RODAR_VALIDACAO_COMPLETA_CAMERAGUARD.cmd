@echo off
setlocal EnableExtensions
set "ROOT=%~dp0"
set "LAUNCHER=%ROOT%scripts\run_cameraguard_full_validation.cmd"
if not exist "%LAUNCHER%" (
  echo [ERRO] Launcher nao encontrado: "%LAUNCHER%"
  pause
  exit /b 2
)
call "%LAUNCHER%" %*
exit /b %ERRORLEVEL%
