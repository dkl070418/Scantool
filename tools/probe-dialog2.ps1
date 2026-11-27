param([int]$Dpi = 200, [switch]$KillFirst, [switch]$ReinitAfterKill)
$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$pub='C:\ProgramData\ScandAllPRO\public_profiles'
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N42 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N42.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null

$tplDsi='H:\Software\Scand\template\base.dsi'; $tplIni='H:\Software\Scand\template\base.ini'
$dsi=[System.IO.File]::ReadAllText($tplDsi)
$dsi=[regex]::Replace($dsi,'(<name>437[67]</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>)\d+(</whole>)','${1}'+$Dpi+'${2}')
[System.IO.File]::WriteAllText((Join-Path $pub 'ScanTool.dsi'),$dsi)
$ini=[System.Text.Encoding]::GetEncoding(936).GetString([System.IO.File]::ReadAllBytes($tplIni))
$ini=[regex]::Replace($ini,'(?m)^PROFILENAME=.*$','PROFILENAME=ScanTool')
[System.IO.File]::WriteAllText((Join-Path $pub 'ScanTool.ini'),$ini,[System.Text.Encoding]::GetEncoding(936))

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
try{ $tBP::Init(); Write-Output "Init#1 OK" }catch{ Write-Output ("Init#1 failed: " + $_.Exception.InnerException.Message) }

if($KillFirst){
  $k=Get-Process FJTWMKIC -ErrorAction SilentlyContinue
  if($k){ $k | Stop-Process -Force; Write-Output ("killed FJTWMKIC " + (($k | ForEach-Object {$_.Id}) -join ',')) }
  else { Write-Output "FJTWMKIC not running (nothing to kill)" }
  Start-Sleep -Milliseconds 800
}

if($ReinitAfterKill){
  try{ $tBP::Exit(); Write-Output "Exit OK" }catch{ Write-Output ("Exit failed: " + $_.Exception.InnerException.Message) }
  Start-Sleep -Milliseconds 500
  try{ $tBP::Init(); Write-Output "Init#2 OK" }catch{ Write-Output ("Init#2 failed: " + $_.Exception.InnerException.Message) }
}

$bp=[Activator]::CreateInstance($tBP)
$form=New-Object System.Windows.Forms.Form
$sl=$bp.GetScannerList($form.Handle)
Write-Output ("scanners = " + ($sl -join ' | '))
if($sl -and $sl.Count -gt 0){ $bp.ScannerName=$sl[0] }
try{ $bp.Load('ScanTool',[int16]0); Write-Output "Load OK" }catch{ Write-Output ("Load failed: " + $_.Exception.InnerException.Message) }
Write-Output "calling dialog ..."
try{
  $bp.ShowScannerSettingsDialog($form.Handle)
  Write-Output "DIALOG CLOSED NORMALLY"
}catch{
  $i=$_.Exception.InnerException; $ec=$null
  if($i){ try{ $ec=$i.GetErrorCode() }catch{} }
  Write-Output ("DIALOG FAILED ECode=" + $ec)
}
