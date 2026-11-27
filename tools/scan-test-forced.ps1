$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
$outDir='H:\Software\Scand\test-output'
$tmpDir='H:\Software\Scand\temp'
New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
Set-Location $appDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N10 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N10.D]::SetDllDirectory($appDir) | Out-Null
Add-Type -AssemblyName System.Windows.Forms | Out-Null

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tScan=$asm.GetType('PFU.ScandAllPRO.Scan')
$tEx=$asm.GetType('PFU.ScandAllPRO.ScandAllPROException')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$names=$bp.GetList([int16]0)
$target = $names | Where-Object { $_ -like 'ZZTEST*' } | Select-Object -First 1
$bp.Load($target,[int16]0)
Write-Output ("profile ScannerName = [" + $bp.ScannerName + "]")
$form=New-Object System.Windows.Forms.Form; $h=$form.Handle
$sl=$bp.GetScannerList($h)
Write-Output ("engine sees = [" + ($sl -join ' | ') + "]")
$bp.ScannerName = $sl[0]
Write-Output ("forced ScannerName = [" + $bp.ScannerName + "]")

$state='C:\Users\admin\AppData\Local\Fujitsu\iCube\FJIC4800.xml'
function ShowState($tag){
  $it=Get-Item $state
  [xml]$x=Get-Content $state -Raw -Encoding UTF8
  $v=@($x.Capabilities.capability | Where-Object { "$($_.name)" -eq '4362' } | ForEach-Object { "$($_.whole)" })
  Write-Output ("[{0}] FJIC4800 4362={1} mtime={2}" -f $tag,($v -join '/'),$it.LastWriteTime.ToString('HH:mm:ss'))
}
ShowState 'BEFORE'
Write-Output ("output before = " + ((Get-ChildItem $outDir -File -ErrorAction SilentlyContinue | Measure-Object).Count))

$sc=[Activator]::CreateInstance($tScan)
$sw=[Diagnostics.Stopwatch]::StartNew()
try{
  $sc.BatchScan($bp,$tmpDir,$h)
  Write-Output ("BatchScan(profile) OK after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s")
}catch{
  $i=$_.Exception.InnerException
  if($i){
    $ec=$i.GetErrorCode()
    Write-Output ("FAILED after " + [math]::Round($sw.Elapsed.TotalSeconds,1) + " s  ECode=" + $ec + " Detail=" + $i.GetDetailCode())
    $tEx.GetFields('Public,Static') | Where-Object { $_.GetValue($null) -eq $ec } | ForEach-Object { Write-Output ("   => " + $_.Name) }
  } else { Write-Output ("   " + $_.Exception.Message) }
}
Start-Sleep -Seconds 2
ShowState 'AFTER'
$files=Get-ChildItem $outDir -File -Recurse -ErrorAction SilentlyContinue
Write-Output ("output after = " + $files.Count)
$files | Select-Object Name,Length,LastWriteTime | Format-Table -AutoSize | Out-String | Write-Output
try{ $tBP::Exit() }catch{}
$form.Dispose()
