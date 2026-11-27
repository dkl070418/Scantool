$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$outDir='H:\Software\Scand\test-output'
$tmpDir='H:\Software\Scand\temp'
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
Set-Location $apiDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N7 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N7.D]::SetDllDirectory($apiDir) | Out-Null

$state='C:\Users\admin\AppData\Local\Fujitsu\iCube\FJIC4800.xml'
function Show-State($tag){
  if(Test-Path $state){
    $it=Get-Item $state
    [xml]$x=Get-Content $state -Raw -Encoding UTF8
    $v=@($x.Capabilities.capability | Where-Object { "$($_.name)" -eq '4362' } | ForEach-Object { "$($_.whole)" })
    Write-Output ("[{0}] FJIC4800 4362 = {1}   mtime={2}" -f $tag,($v -join '/'),$it.LastWriteTime.ToString('HH:mm:ss'))
  }
}
Show-State 'BEFORE'
Write-Output ("output files before: " + ((Get-ChildItem $outDir -File -ErrorAction SilentlyContinue | Measure-Object).Count))

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tBP::Init() | Out-Null
Write-Output "Init OK"

$bp=[Activator]::CreateInstance($tBP)
$names=$bp.GetList([int16]0)
$target = $names | Where-Object { $_ -like 'ZZTEST*' } | Select-Object -First 1
Write-Output ("target profile = [" + $target + "]")
Write-Output ("HIGHLIGHT patched value in dsi should be 205")

$sc=[Activator]::CreateInstance($tScan)
$hwnd=(Get-Process -Id $PID).MainWindowHandle
Write-Output ("hwnd = " + $hwnd)

$sw=[Diagnostics.Stopwatch]::StartNew()
try{
  Write-Output "calling BatchScan by name ..."
  $sc.BatchScan($target,[int16]0,$tmpDir,$true,[IntPtr]$hwnd)
  Write-Output ("BatchScan returned OK after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s")
}catch{
  $e=$_.Exception
  Write-Output ("BatchScan threw after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s: " + $e.GetType().Name)
  Write-Output ("   message: " + $e.Message)
  if($e.InnerException){
    $i=$e.InnerException
    Write-Output ("   inner: " + $i.GetType().Name + " : " + $i.Message)
    try{ Write-Output ("   ECode=" + $i.GetErrorCode() + " DetailCode=" + $i.GetDetailCode() + " Detail=" + $i.GetDetailMessage()) }catch{}
  }
}
Start-Sleep -Seconds 2
Show-State 'AFTER'
$files=Get-ChildItem $outDir -File -Recurse -ErrorAction SilentlyContinue
Write-Output ("output files after: " + $files.Count)
$files | Select-Object Name,Length,LastWriteTime | Format-Table -AutoSize | Out-String | Write-Output
try{ $tBP::Exit() }catch{}
