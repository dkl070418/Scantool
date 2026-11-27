$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$outDir='H:\Software\Scand\test-output'
$tmpDir='H:\Software\Scand\temp'
Set-Location $appDir
Write-Output ("CWD = " + (Get-Location).Path)
Write-Output ("host exe = " + (Get-Process -Id $PID).Path)
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N9 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N9.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tEx=$asm.GetType('PFU.ScandAllPRO.ScandAllPROException')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$names=$bp.GetList([int16]0)
$target = $names | Where-Object { $_ -like 'ZZTEST*' } | Select-Object -First 1
Write-Output ("target = [" + $target + "]")

Write-Output "=== try GetScannerList (device enumeration through the engine) ==="
$form=New-Object System.Windows.Forms.Form; $form.Text='Probe'; $h=$form.Handle
try{
  $sl=$bp.GetScannerList($h)
  Write-Output ("   GetScannerList -> " + $sl.Count + " : " + ($sl -join ' | '))
}catch{
  $i=$_.Exception.InnerException
  Write-Output ("   GetScannerList failed: " + $(if($i){$i.Message}else{$_.Exception.Message}))
  if($i){ try{ $ec=$i.GetErrorCode(); Write-Output ("   ECode=" + $ec); $tEx.GetFields('Public,Static') | Where-Object { $_.GetValue($null) -eq $ec } | ForEach-Object { Write-Output ("   => " + $_.Name) }; Write-Output ("   Detail=" + $i.GetDetailCode()) }catch{} }
}

$sc=[Activator]::CreateInstance($tScan)
Write-Output "=== BatchScan with CWD=app dir ==="
try{
  $sc.BatchScan($target,[int16]0,$tmpDir,$true,$h)
  Write-Output "   OK"
}catch{
  $i=$_.Exception.InnerException
  if($i){
    $ec=$i.GetErrorCode()
    Write-Output ("   ECode=" + $ec + "  Detail=" + $i.GetDetailCode())
    $tEx.GetFields('Public,Static') | Where-Object { $_.GetValue($null) -eq $ec } | ForEach-Object { Write-Output ("   => " + $_.Name) }
  } else { Write-Output ("   " + $_.Exception.Message) }
}
try{ $tBP::Exit() }catch{}
$form.Dispose()
