@echo off
setlocal EnableExtensions
cd /d "%~dp0"
title CameraGuard R016.13 - Validacao completa
call "%~dp0RODAR_VALIDACAO_COMPLETA_CAMERAGUARD.cmd" %*
exit /b %ERRORLEVEL%
