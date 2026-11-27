$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$pub='C:\ProgramData\ScandAllPRO\public_profiles'
$outDir='H:\Software\Scand\test-output'
$tmpDir='H:\Software\Scand\temp'
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N31 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N31.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null
Add-Type -AssemblyName System.Drawing

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tEx=$asm.GetType('PFU.ScandAllPRO.ScandAllPROException')
$tBP::Init() | Out-Null
$probe=[Activator]::CreateInstance($tBP)
$names=$probe.GetList([int16]0)
Write-Output ("profiles: " + ($names -join ' | '))
$srcName=$names | Where-Object { $_ -notlike 'ZZTEST*' } | Select-Object -First 1
$testName=$names | Where-Object { $_ -like 'ZZTEST*' } | Select-Object -First 1
Write-Output ("source profile = [" + $srcName + "]  test profile = [" + $testName + "]")
if(-not $srcName){ Write-Output "NO SOURCE PROFILE"; exit 1 }

# ---------- rebuild test profile from source (ASCII-only paths) ----------
$srcIni=Join-Path $pub ($srcName + '.ini')
$srcDsi=Join-Path $pub ($srcName + '.dsi')
$dstIni=Join-Path $pub ($testName + '.ini')
$dstDsi=Join-Path $pub ($testName + '.dsi')
Write-Output ("src exists: ini=" + (Test-Path $srcIni) + " dsi=" + (Test-Path $srcDsi))

$iniTxt=[System.Text.Encoding]::GetEncoding(936).GetString([System.IO.File]::ReadAllBytes($srcIni))
$nr=[System.Text.RegularExpressions.MatchEvaluator]{ param($m) $m.Groups[1].Value + 'H:\Software\Scand\test-output' }
foreach($k in 'SAVEFOLDER','SAVEFOLDER_2','SAVESUBFOLDER','SAVESUBFOLDER_2'){
  $iniTxt=[regex]::Replace($iniTxt,"(?m)^($k=).*$",$nr)
}
$iniTxt=[regex]::Replace($iniTxt,'(?m)^PROFILENAME=.*$',('PROFILENAME=' + $testName))
$iniTxt=[regex]::Replace($iniTxt,'(?m)^PREPROFILENAME=.*$',('PREPROFILENAME=' + $testName))
$iniTxt=[regex]::Replace($iniTxt,'(?m)^SCANCONTINUE=.*$','SCANCONTINUE=0')
[System.IO.File]::WriteAllText($dstIni,$iniTxt,[System.Text.Encoding]::GetEncoding(936))

$dsiTxt=[System.IO.File]::ReadAllText($srcDsi)
$dsiTxt=[regex]::Replace($dsiTxt,'(<name>4362</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>)\d+(</whole>)','${1}205${2}')
$dsiTxt=[regex]::Replace($dsiTxt,'(<name>437[67]</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>)200(</whole>)','${1}100${2}')
[System.IO.File]::WriteAllText($dstDsi,$dsiTxt)

Write-Output ("rebuilt: ini=" + (Get-Item $dstIni).Length + "B  dsi=" + (Get-Item $dstDsi).Length + "B")
Write-Output ("  437x res  = " + ((@([regex]::Matches($dsiTxt,'<name>437[67]</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>(\d+)</whole>')|%{$_.Groups[1].Value})) -join ','))
Write-Output ("  4362 high = " + ((@([regex]::Matches($dsiTxt,'<name>4362</name><containerType>\d+</containerType><valueType>\d+</valueType><whole>(\d+)</whole>')|%{$_.Groups[1].Value})) -join ','))

# ---------- scan ----------
$bp=[Activator]::CreateInstance($tBP)
$bp.Load($testName,[int16]0)
$form=New-Object System.Windows.Forms.Form; $form.Text='OwnerDlg'
$h=$form.Handle
$sl=$bp.GetScannerList($h)
if($sl.Count -eq 0){ Write-Output "NO SCANNER"; exit 1 }
$bp.ScannerName=$sl[0]
Write-Output ("scanner = " + $bp.ScannerName + " ; scanning ... (waiting for paper is normal, click Finish to end)")
$sc=[Activator]::CreateInstance($tScan)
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
try{ $tBP::Exit() }catch{}
$form.Dispose()
Start-Sleep -Seconds 2
Write-Output "`n=== output files ==="
foreach($f in (Get-ChildItem $outDir -File -Filter *.jpg | Sort-Object Name)){
  $b=[System.Drawing.Bitmap]::FromFile($f.FullName)
  Write-Output ("  {0}  {1,5}x{2,-5}  dpi={3}  {4}" -f $f.Name,$b.Width,$b.Height,[math]::Round($b.HorizontalResolution),$f.LastWriteTime.ToString('HH:mm:ss'))
  $b.Dispose()
}
