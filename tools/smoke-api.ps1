$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N40 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N40.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tEx=$asm.GetType('PFU.ScandAllPRO.ScandAllPROException')

Write-Output "=== error code map (1100-1130, 2020-2035, 2060-2070) ==="
$tEx.GetFields('Public,Static') | ForEach-Object {
  $v=$_.GetValue($null)
  if(($v -ge 1100 -and $v -le 1130) -or ($v -ge 2020 -and $v -le 2035) -or ($v -ge 2060 -and $v -le 2070)){
    Write-Output ("   {0,-45} = {1}" -f $_.Name,$v)
  }
}

Write-Output "`n=== property types ==="
foreach($pn in 'JPEGQuality','ScannerName','FolderName','FileFormat','CompressionType','ColorFormat'){
  $p=$tBP.GetProperty($pn)
  if($p){ Write-Output ("   {0,-16} type={1}  isEnum={2}" -f $pn,$p.PropertyType.FullName,$p.PropertyType.IsEnum) }
  else { Write-Output ("   {0,-16} <not found>" -f $pn) }
}
$tEnum=$asm.GetType('PFU.ScandAllPRO.BatchProfile+JPEG_QUALITY')
if($tEnum){ Write-Output ("   JPEG_QUALITY enum: " + (([Enum]::GetNames($tEnum)) -join ',') + "  isEnum=" + $tEnum.IsEnum) }

Write-Output "`n=== init + load ==="
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$names=$bp.GetList([int16]0)
$target = $names | Where-Object { $_ -notlike 'ZZTEST*' -and $_ -notlike 'ScanTool' } | Select-Object -First 1
Write-Output ("   load: " + $target)
$bp.Load($target,[int16]0)
Write-Output ("   ScannerName (from profile) = " + $bp.ScannerName)
try{
  Write-Output ("   JPEGQuality current = " + $bp.JPEGQuality + "  (runtime type " + $bp.JPEGQuality.GetType().Name + ")")
}catch{ Write-Output ("   JPEGQuality read failed: " + $_.Exception.Message) }
$form=New-Object System.Windows.Forms.Form
$h=$form.Handle
$sl=$bp.GetScannerList($h)
Write-Output ("   scanners: " + ($sl -join ' | '))
$bp.ScannerName=$sl[0]
Write-Output ("   ScannerName (forced) = " + $bp.ScannerName)

Write-Output "`n=== try set JPEGQuality with raw int16 ==="
try{ $bp.JPEGQuality=[int16]6; Write-Output ("   ok -> " + $bp.JPEGQuality) }catch{ Write-Output ("   failed: " + $_.Exception.InnerException.Message) }

Write-Output "`n=== call ShowScannerSettingsDialog (may throw immediately) ==="
$sw=[Diagnostics.Stopwatch]::StartNew()
try{
  $bp.ShowScannerSettingsDialog($h)
  Write-Output ("   returned OK after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s  (a dialog may have opened/closed)")
}catch{
  $i=$_.Exception.InnerException
  $ec=$null
  if($i){ try{ $ec=$i.GetErrorCode() }catch{} }
  Write-Output ("   FAILED after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s  ECode=" + $ec)
  $tEx.GetFields('Public,Static') | Where-Object { $_.GetValue($null) -eq $ec } | ForEach-Object { Write-Output ("   => " + $_.Name) }
}
try{ $tBP::Exit() }catch{}
$form.Dispose()

