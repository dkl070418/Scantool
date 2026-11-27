$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$pub='C:\ProgramData\ScandAllPRO\public_profiles'
$stage='H:\Software\Scand\staging'
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N43 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N43.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null

# 生成 200dpi 的 ScanTool 配置，输出到 staging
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
Get-ChildItem $stage -File -ErrorAction SilentlyContinue | Remove-Item -Force

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$sc=[Activator]::CreateInstance($tScan)
$form=New-Object System.Windows.Forms.Form
$sl=$bp.GetScannerList($form.Handle)
Write-Output ("scanners: " + ($sl -join ' | '))
$bp.ScannerName=$sl[0]
$bp.Load('ScanTool',[int16]0)
Write-Output "calling BatchScan (will block if it opens the DS and waits for paper)"
$sw=[Diagnostics.Stopwatch]::StartNew()
try{
  $sc.BatchScan($bp,$stage,$form.Handle)
  Write-Output ("BatchScan returned after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + "s")
}catch{
  $i=$_.Exception.InnerException; $ec=$null
  if($i){ try{ $ec=$i.GetErrorCode() }catch{} }
  Write-Output ("BatchScan FAILED ECode=" + $ec + " after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + "s")
}
