$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$outDir='H:\Software\Scand\test-output'
$tmpDir='H:\Software\Scand\temp'
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N20 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N20.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null
Add-Type -AssemblyName System.Drawing

$before=@(Get-ChildItem $outDir -File -Filter *.jpg -ErrorAction SilentlyContinue)
Write-Output ("BEFORE: " + $before.Count + " files")
foreach($f in $before){
  $b=[System.Drawing.Bitmap]::FromFile($f.FullName)
  Write-Output ("   {0}  {1}x{2}" -f $f.Name,$b.Width,$b.Height)
  $b.Dispose()
}

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tEx=$asm.GetType('PFU.ScandAllPRO.ScandAllPROException')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$names=$bp.GetList([int16]0)
Write-Output ("profiles: " + ($names -join ' | '))
$target=$names | Where-Object { $_ -like 'ZZTEST*' } | Select-Object -First 1
if(-not $target){ Write-Output "NO TEST PROFILE"; exit 1 }
$bp.Load($target,[int16]0)
$form=New-Object System.Windows.Forms.Form; $form.Text='OwnerDlg'
$h=$form.Handle
$sl=$bp.GetScannerList($h)
Write-Output ("scanners: " + ($sl -join ' | '))
if($sl.Count -eq 0){ Write-Output "NO SCANNER"; exit 1 }
$bp.ScannerName=$sl[0]
Write-Output ("target=" + $target + "  scanner=" + $bp.ScannerName)

$sc=[Activator]::CreateInstance($tScan)
$sw=[Diagnostics.Stopwatch]::StartNew()
Write-Output "scanning ..."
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
$after=@(Get-ChildItem $outDir -File -Filter *.jpg -ErrorAction SilentlyContinue)
$new=$after | Where-Object { $before.Name -notcontains $_.Name }
Write-Output ("`nAFTER: total " + $after.Count + ", new " + $new.Count)
foreach($f in $new){
  $b=[System.Drawing.Bitmap]::FromFile($f.FullName)
  Write-Output ("   NEW {0}  {1}x{2}  {3}" -f $f.Name,$b.Width,$b.Height,$f.LastWriteTime.ToString('HH:mm:ss'))
  $b.Dispose()
}
try{ $tBP::Exit() }catch{}
$form.Dispose()
