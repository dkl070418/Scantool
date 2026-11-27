$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$outDir='H:\Software\Scand\test-output'
$tmpDir='H:\Software\Scand\temp'
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
Set-Location $apiDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N8 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N8.D]::SetDllDirectory($apiDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tEx=$asm.GetType('PFU.ScandAllPRO.ScandAllPROException')

Write-Output "=== map of error codes ==="
$tEx.GetFields('Public,Static') | ForEach-Object {
  $val=$_.GetValue($null)
  if($val -eq 2064 -or $val -eq 2065 -or $val -in 2060..2070){ Write-Output ("   *** " + $_.Name + " = " + $val) }
}
Write-Output "   (2064 lookup:)"
$tEx.GetFields('Public,Static') | Where-Object { $_.GetValue($null) -eq 2064 } | ForEach-Object { Write-Output ("   -> " + $_.Name) }

$state='C:\Users\admin\AppData\Local\Fujitsu\iCube\FJIC4800.xml'
function Show-State($tag){
  $it=Get-Item $state
  [xml]$x=Get-Content $state -Raw -Encoding UTF8
  $v=@($x.Capabilities.capability | Where-Object { "$($_.name)" -eq '4362' } | ForEach-Object { "$($_.whole)" })
  Write-Output ("[{0}] FJIC4800 4362 = {1}  mtime={2}" -f $tag,($v -join '/'),$it.LastWriteTime.ToString('HH:mm:ss'))
}

Write-Output "`n=== creating hidden owner window ==="
$form=New-Object System.Windows.Forms.Form
$form.Text='ScanTestOwner'
$h=$form.Handle
Write-Output ("   handle = " + $h)

$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$names=$bp.GetList([int16]0)
$target = $names | Where-Object { $_ -like 'ZZTEST*' } | Select-Object -First 1
Write-Output ("target = [" + $target + "]")

$sc=[Activator]::CreateInstance($tScan)
Show-State 'BEFORE'
$sw=[Diagnostics.Stopwatch]::StartNew()
Write-Output "calling BatchScan(name,type,tmp,noErrDlg,hwnd) ..."
try{
  $sc.BatchScan($target,[int16]0,$tmpDir,$true,$h)
  Write-Output ("   OK after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s")
}catch{
  $e=$_.Exception; $i=$e.InnerException
  Write-Output ("   FAILED after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s")
  if($i){
    Write-Output ("   " + $i.GetType().Name + " : " + $i.Message)
    try{
      $ec=$i.GetErrorCode()
      Write-Output ("   ECode=" + $ec)
      $tEx.GetFields('Public,Static') | Where-Object { $_.GetValue($null) -eq $ec } | ForEach-Object { Write-Output ("   => " + $_.Name) }
      Write-Output ("   DetailCode=" + $i.GetDetailCode())
    }catch{}
  } else { Write-Output ("   " + $e.Message) }
}
Start-Sleep -Seconds 2
Show-State 'AFTER'
$files=Get-ChildItem $outDir -File -Recurse -ErrorAction SilentlyContinue
Write-Output ("output files: " + $files.Count)
$files | Select-Object Name,Length,LastWriteTime | Format-Table -AutoSize | Out-String | Write-Output
try{ $tBP::Exit() }catch{}
$form.Dispose()
