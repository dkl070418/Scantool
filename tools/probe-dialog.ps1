param([int]$Dpi = 200, [string]$Profile = 'ScanTool')
$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$pub='C:\ProgramData\ScandAllPRO\public_profiles'
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N41 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N41.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null

# 用模板生成指定 DPI 的 ScanTool 配置
$tplDsi = 'H:\Software\Scand\template\base.dsi'
$tplIni = 'H:\Software\Scand\template\base.ini'
$dsi = [System.IO.File]::ReadAllText($tplDsi)
$dsi = [regex]::Replace($dsi,'(<name>437[67]</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>)\d+(</whole>)','${1}'+$Dpi+'${2}')
[System.IO.File]::WriteAllText((Join-Path $pub ($Profile + '.dsi')), $dsi)
$ini = [System.Text.Encoding]::GetEncoding(936).GetString([System.IO.File]::ReadAllBytes($tplIni))
$ini = [regex]::Replace($ini,'(?m)^PROFILENAME=.*$','PROFILENAME='+$Profile)
$ini = [regex]::Replace($ini,'(?m)^SCANCONTINUE=.*$','SCANCONTINUE=0')
[System.IO.File]::WriteAllText((Join-Path $pub ($Profile + '.ini')), $ini, [System.Text.Encoding]::GetEncoding(936))

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$bp.Load($Profile,[int16]0)
$form=New-Object System.Windows.Forms.Form
$sl=$bp.GetScannerList($form.Handle)
if($sl.Count -gt 0){ $bp.ScannerName=$sl[0] }
Write-Output ("DPI=" + $Dpi + "  scanner=" + $bp.ScannerName + "  -> calling dialog")
$sw=[Diagnostics.Stopwatch]::StartNew()
try{
  $bp.ShowScannerSettingsDialog($form.Handle)
  Write-Output ("DPI=" + $Dpi + "  DIALOG-CLOSED-NORMALLY after " + [math]::Round($sw.Elapsed.TotalSeconds,1))
}catch{
  $i=$_.Exception.InnerException
  $ec=$null; if($i){ try{ $ec=$i.GetErrorCode() }catch{} }
  Write-Output ("DPI=" + $Dpi + "  FAILED ECode=" + $ec + " after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + "s")
}
