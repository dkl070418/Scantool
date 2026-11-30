@echo off
chcp 65001 >nul
rem 扫描后处理服务（Windows / SMX-3）控制台
rem 双击运行：状态 / 启停 / 健康检查 / 看日志。服务、依赖（libs）都在本文件夹里。
setlocal enabledelayedexpansion
cd /d "%~dp0"
set "ROOT=%~dp0"
set "LOGFILE=%ROOT%service.log"
set "ERRLOG=%ROOT%service.err.log"

:menu
cls
echo ============================================================
echo             扫描后处理服务（Windows / SMX-3）
echo ============================================================
call :status
echo ------------------------------------------------------------
echo   1) 启动服务      2) 停止服务      3) 重启服务
echo   4) 健康检查      5) 看最近日志    6) 打开所在文件夹
echo   0) 退出
echo ------------------------------------------------------------
set /p choice=请选择 [0-6]:
if "%choice%"=="1" (powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%start-service.ps1" & pause & goto menu)
if "%choice%"=="2" (powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%stop-service.ps1" & pause & goto menu)
if "%choice%"=="3" (powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%stop-service.ps1" & powershell -NoProfile -ExecutionPolicy Bypass -File "%ROOT%start-service.ps1" & pause & goto menu)
if "%choice%"=="4" (echo. & curl -s --max-time 5 http://127.0.0.1:18080/healthz & echo. & pause & goto menu)
if "%choice%"=="5" (echo ---- service.log 最后 25 行 ---- & powershell -NoProfile -Command "if (Test-Path '%LOGFILE%') { Get-Content -Tail 25 '%LOGFILE%' } else { '没有日志' }" & echo ---- service.err.log ---- & powershell -NoProfile -Command "if (Test-Path '%ERRLOG%') { Get-Content -Tail 15 '%ERRLOG%' }" & pause & goto menu)
if "%choice%"=="6" (start "" "%ROOT%" & goto menu)
if "%choice%"=="0" exit /b 0
goto menu

:status
set "RUNPID="
for /f "tokens=*" %%p in ('powershell -NoProfile -Command "((Get-CimInstance Win32_Process -Filter \"Name='python.exe' or Name='pythonw.exe'\" ^| Where-Object { $_.CommandLine -like '*scand_post_service.py*' } ^| Select-Object -First 1).ProcessId)"') do set "RUNPID=%%p"
if defined RUNPID (
  echo 服务状态 : 运行中（PID !RUNPID!，端口 18080）
  echo 健康检查 : & curl -s --max-time 4 http://127.0.0.1:18080/healthz & echo.
) else (
  echo 服务状态 : 未运行
)
exit /b 0
