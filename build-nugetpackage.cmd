@echo off
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0builder\build-nugetpackage.ps1" -Root "%~dp0." %*
set "EXITCODE=%ERRORLEVEL%"
if not "%EXITCODE%"=="0" echo Paketleme basarisiz oldu (cikis kodu: %EXITCODE%).
if "%~1"=="" pause
exit /b %EXITCODE%
