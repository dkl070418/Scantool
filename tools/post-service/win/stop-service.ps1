# Stop the ScandTool post-processing service (Windows / SMX-3). ASCII only.
$procs = Get-CimInstance Win32_Process -Filter "Name='python.exe' or Name='pythonw.exe'" |
         Where-Object { $_.CommandLine -like '*scand_post_service.py*' }
if (-not $procs) { Write-Host "not running"; exit 0 }
foreach ($p in $procs) {
    try { Stop-Process -Id $p.ProcessId -Force -ErrorAction Stop; Write-Host ("stopped PID " + $p.ProcessId) }
    catch { Write-Host ("failed to stop PID " + $p.ProcessId + ": " + $_.Exception.Message) }
}
