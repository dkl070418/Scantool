$ErrorActionPreference='Continue'
$apiDir='C:\Program Files (x86)\fiScanner\ScandAll PRO\API'
$appDir='C:\Program Files (x86)\fiScanner\ScandAll PRO'
Set-Location $apiDir
$env:PATH = "$apiDir;$appDir;" + $env:PATH
Add-Type -Namespace N6 -Name D -MemberDefinition '[DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string lpPathName);'
[N6.D]::SetDllDirectory($apiDir) | Out-Null

$state='C:\Users\admin\AppData\Local\Fujitsu\iCube\FJIC4800.xml'
function Show-State($tag){
  if(Test-Path $state){
    $it=Get-Item $state
    [xml]$x=Get-Content $state -Raw -Encoding UTF8
    $v=@($x.Capabilities.capability | Where-Object { "$($_.name)" -eq '4362' } | ForEach-Object { "$($_.whole)" })
    Write-Output ("  [{0}] FJIC4800.xml mtime={1}  4362={2}" -f $tag,$it.LastWriteTime.ToString('HH:mm:ss'),($v -join '/'))
  } else { Write-Output ("  [{0}] state file missing" -f $tag) }
}
Show-State 'before'

$asm=[System.Reflection.Assembly]::LoadFrom((Join-Path $apiDir 'PFU.ScandAllPRO.dll'))
$tBP=$asm.GetType('PFU.ScandAllPRO.BatchProfile')
$tBP::Init() | Out-Null
$bp=[Activator]::CreateInstance($tBP)
$names=$bp.GetList([int16]0)
Write-Output ("public profiles: " + ($names -join ' | '))
$target = $names | Where-Object { $_ -like 'ZZTEST*' } | Select-Object -First 1
Write-Output ("target = [" + $target + "]")
try{
  $bp.Load($target,[int16]0)
  Write-Output "Load OK"
  Write-Output ("   Name=" + $bp.Name + "  FileFormat=" + $bp.FileFormat + "  FolderName=" + $bp.FolderName)
}catch{
  Write-Output ("Load FAILED: " + $_.Exception.Message)
  if($_.Exception.InnerException){ Write-Output ("   inner: " + $_.Exception.InnerException.Message) }
}
Start-Sleep -Seconds 3
Show-State 'after Load'
try{ $tBP::Exit() }catch{}
Start-Sleep -Seconds 1
Show-State 'after Exit'
