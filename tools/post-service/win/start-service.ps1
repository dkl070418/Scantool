# Start the ScandTool post-processing service (Windows / SMX-3).
# Keep this file ASCII-only: Windows PowerShell 5.1 mis-parses .ps1 files with CJK text.
# Runtime deps (Pillow, numpy) live in .\libs and are injected via PYTHONPATH.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$py = 'C:\Program Files\Python312\python.exe'
if (-not (Test-Path $py)) { $py = 'python' }
$env:PYTHONPATH = Join-Path $root 'libs'
$log = Join-Path $root 'service.log'
$err = Join-Path $root 'service.err.log'

$running = Get-CimInstance Win32_Process -Filter "Name='python.exe' or Name='pythonw.exe'" |
           Where-Object { $_.CommandLine -like '*scand_post_service.py*' }
if ($running) {
    Write-Host ("already running, PID " + ($running | Select-Object -First 1).ProcessId)
    exit 0
}

$p = Start-Process -FilePath $py -ArgumentList (Join-Path $root 'scand_post_service.py') `
                   -WorkingDirectory $root -WindowStyle Hidden -PassThru `
                   -RedirectStandardOutput $log -RedirectStandardError $err
Start-Sleep -Seconds 2
Write-Host ("started, PID " + $p.Id)
try {
    $h = Invoke-RestMethod -Uri 'http://127.0.0.1:18080/healthz' -TimeoutSec 5
    Write-Host ("healthz OK: version=" + $h.version + " encoder=" + $h.encoder + " magick=" + $h.magick + " pillow=" + $h.pillow)
} catch {
    Write-Host "healthz FAILED, see service.err.log"
    if (Test-Path $err) { Get-Content $err -Tail 20 }
}
