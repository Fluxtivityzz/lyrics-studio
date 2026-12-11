@echo off
setlocal
cd /d "%~dp0"
set "PYTHONHOME="
set "PYTHONPATH="
set "PYTHONNOUSERSITE=1"
set "PYTHONUTF8=1"
runtime\python\python.exe -m kara_align.setup_japanese_alignment
set "setup_status=%ERRORLEVEL%"
echo.
pause
exit /b %setup_status%
