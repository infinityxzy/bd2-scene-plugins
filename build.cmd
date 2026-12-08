@echo off
rem Double click friendly wrapper around build.ps1
setlocal
if "%~1"=="" (
  set /p GAMEPATH=Game folder (e.g. E:\Neowiz\Browndust2\BrownDust2_10000002): 
) else (
  set GAMEPATH=%~1
)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" -GamePath "%GAMEPATH%"
pause
