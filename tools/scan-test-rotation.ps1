$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$pub='C:\ProgramData\ScandAllPRO\public_profiles'
$outDir='H:\Software\Scand\test-output'
$tmpDir='H:\Software\Scand\temp'
$dsi="$pub\ZZTEST205.dsi"
$ini="$pub\ZZTEST205.ini"

# 1) 记录基线尺寸
Add-Type -AssemblyName System.Drawing
$base=@()
foreach($f in (Get-ChildItem $outDir -File -Filter *.jpg)){
  $b=[System.Drawing.Bitmap]::FromFile($f.FullName)
  $base += ("{0}={1}x{2}" -f $f.Name,$b.Width,$b.Height)
  $b.Dispose()
}
Write-Output ("baseline images: " + ($base -join ' '))

# 2) .ini 改为不连续扫描
$t=[System.Text.Encoding]::GetEncoding(936).GetString([System.IO.File]::ReadAllBytes($ini))
$t2=[regex]::Replace($t,'(?m)^SCANCONTINUE=.*$','SCANCONTINUE=0')
[System.IO.File]::WriteAllText($ini,$t2,[System.Text.Encoding]::GetEncoding(936))
Write-Output ("ini SCANCONTINUE -> 0 : " + ($t2 -match '(?m)^SCANCONTINUE=0\s*$'))

# 3) .dsi 改 ROTATION 4385: 0 -> 1
$d=[System.IO.File]::ReadAllText($dsi)
Write-Output ("rotation before: " + ((@([regex]::Matches($d,'<name>4385</name><containerType>\d+</containerType><valueType>\d+</valueType><value>(\d+)</value>') | ForEach-Object { $_.Groups[1].Value })) -join ','))
$d2=[regex]::Replace($d,'(<name>4385</name><containerType>\d+</containerType><valueType>\d+</valueType><value>)\d+(</value>)','${1}1${2}')
[System.IO.File]::WriteAllText($dsi,$d2)
Write-Output ("rotation after : " + ((@([regex]::Matches($d2,'<name>4385</name><containerType>\d+</containerType><valueType>\d+</valueType><value>(\d+)</value>') | ForEach-Object { $_.Groups[1].Value })) -join ','))

# 4) 驱动栈复位
$k=Get-Process FJTWMKIC -ErrorAction SilentlyContinue
if($k){ Stop-Process -Id $k.Id -Force; Write-Output ("killed FJTWMKIC " + $k.Id) }
Start-Sleep -Seconds 1

# 5) 扫描
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N11 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N11.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null
$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tEx=$asm.GetType('PFU.ScandAllPRO.ScandAllPROException')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$names=$bp.GetList([int16]0)
$target=$names | Where-Object { $_ -like 'ZZTEST*' } | Select-Object -First 1
$bp.Load($target,[int16]0)
$form=New-Object System.Windows.Forms.Form; $h=$form.Handle
$sl=$bp.GetScannerList($h)
$bp.ScannerName=$sl[0]
Write-Output ("profile=" + $target + "  scanner=" + $bp.ScannerName + "  continue=" + $bp.DoCreateTemporaryFile)

$sc=[Activator]::CreateInstance($tScan)
$before=(Get-ChildItem $outDir -File -Filter *.jpg | Measure-Object).Count
$sw=[Diagnostics.Stopwatch]::StartNew()
try{
  $sc.BatchScan($bp,$tmpDir,$h)
  Write-Output ("BatchScan OK after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s")
}catch{
  $i=$_.Exception.InnerException
  if($i){
    $ec=$i.GetErrorCode()
    Write-Output ("FAILED after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s ECode=" + $ec + " Detail=" + $i.GetDetailCode())
    $tEx.GetFields('Public,Static') | Where-Object { $_.GetValue($null) -eq $ec } | ForEach-Object { Write-Output ("   => " + $_.Name) }
  } else { Write-Output ("   " + $_.Exception.Message) }
}
Start-Sleep -Seconds 2
$files=Get-ChildItem $outDir -File -Filter *.jpg
Write-Output ("files now = " + $files.Count + "  (before " + $before + ")")
foreach($f in $files){
  $b=[System.Drawing.Bitmap]::FromFile($f.FullName)
  Write-Output ("   {0,-15} {1}x{2}  {3}" -f $f.Name,$b.Width,$b.Height,$f.LastWriteTime.ToString('HH:mm:ss'))
  $b.Dispose()
}
try{ $tBP::Exit() }catch{}
$form.Dispose()

# 6) 还原 .dsi 的 rotation
[System.IO.File]::WriteAllText($dsi,$d)
Write-Output ("rotation restored to 0 : " + ($d -match '<name>4385</name><containerType>5</containerType><valueType>4</valueType><value>0</value>'))
