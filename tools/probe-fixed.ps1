param([string]$What = 'scan')
$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$pub='C:\ProgramData\ScandAllPRO\public_profiles'
$stage='H:\Software\Scand\staging'
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N44 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N44.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null

# 生成 ScanTool 配置（200dpi，输出到 staging）
$dsi=[System.IO.File]::ReadAllText('H:\Software\Scand\template\base.dsi')
$dsi=[regex]::Replace($dsi,'(<name>437[67]</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>)\d+(</whole>)','${1}200${2}')
[System.IO.File]::WriteAllText((Join-Path $pub 'ScanTool.dsi'),$dsi)
$ini=[System.Text.Encoding]::GetEncoding(936).GetString([System.IO.File]::ReadAllBytes('H:\Software\Scand\template\base.ini'))
$nr=[System.Text.RegularExpressions.MatchEvaluator]{ param($m) $m.Groups[1].Value + $stage }
foreach($k in 'SAVEFOLDER','SAVEFOLDER_2','SAVESUBFOLDER','SAVESUBFOLDER_2'){ $ini=[regex]::Replace($ini,"(?m)^($k=).*$",$nr) }
$ini=[regex]::Replace($ini,'(?m)^PROFILENAME=.*$','PROFILENAME=ScanTool')
$ini=[regex]::Replace($ini,'(?m)^SCANCONTINUE=.*$','SCANCONTINUE=0')
[System.IO.File]::WriteAllText((Join-Path $pub 'ScanTool.ini'),$ini,[System.Text.Encoding]::GetEncoding(936))
if(-not (Test-Path $stage)){ New-Item -ItemType Directory -Path $stage | Out-Null }

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$form=New-Object System.Windows.Forms.Form

# ★ 正确顺序：先 Load，再枚举，再覆盖 ScannerName
$bp.Load('ScanTool',[int16]0)
Write-Output ("after Load, ScannerName = [" + $bp.ScannerName + "]")
$sl=$bp.GetScannerList($form.Handle)
Write-Output ("scanners = " + ($sl -join ' | '))
if($sl -and $sl.Count -gt 0){ $bp.ScannerName=$sl[0] }
Write-Output ("forced ScannerName = [" + $bp.ScannerName + "]")

if($What -eq 'dialog'){
  Write-Output "calling ShowScannerSettingsDialog ..."
  try{ $bp.ShowScannerSettingsDialog($form.Handle); Write-Output "DIALOG CLOSED NORMALLY" }
  catch{ $i=$_.Exception.InnerException; $ec=$null; if($i){ try{$ec=$i.GetErrorCode()}catch{} }; Write-Output ("DIALOG FAILED ECode=" + $ec) }
} else {
  $sc=[Activator]::CreateInstance($tScan)
  Write-Output "calling BatchScan ..."
  try{ $sc.BatchScan($bp,$stage,$form.Handle); Write-Output "BATCHSCAN RETURNED" }
  catch{ $i=$_.Exception.InnerException; $ec=$null; if($i){ try{$ec=$i.GetErrorCode()}catch{} }; Write-Output ("BATCHSCAN FAILED ECode=" + $ec) }
}
