@echo off
rem Run the post-processing service with logging. Used by the scheduled task ScandPostService.
cd /d "%~dp0"
set "PY=C:\Program Files\Python312\python.exe"
if not exist "%PY%" set "PY=python"
"%PY%" "%~dp0scand_post_service.py" >> "%~dp0service.log" 2>> "%~dp0service.err.log"
