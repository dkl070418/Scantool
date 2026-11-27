$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N13 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N13.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null
$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$form=New-Object System.Windows.Forms.Form
try{
  $sl=$bp.GetScannerList($form.Handle)
  Write-Output ("GetScannerList OK -> " + ($sl -join ' | '))
}catch{
  $i=$_.Exception.InnerException
  Write-Output ("GetScannerList failed: " + $(if($i){$i.Message}else{$_.Exception.Message}))
}
Write-Output ("profiles now: " + (($bp.GetList([int16]0)) -join ' | '))
try{ $tBP::Exit() }catch{}
$form.Dispose()
