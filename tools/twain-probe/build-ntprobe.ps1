# build-ntprobe.ps1 - build NtProbe.exe (x86 console) against the NTwain library
# ASCII only.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$src  = Join-Path $here 'NtProbe.cs'
$out  = Join-Path $here 'NtProbe.exe'
$csc  = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
$ntwain = 'D:\TOOLS\embedded\dotnet\ntwain\extract-3.1.0\lib\net40-client\NTwain.dll'
if (-not (Test-Path $ntwain)) { throw "NTwain.dll not found: $ntwain" }
if (-not (Test-Path $src)) { throw "source not found: $src" }

$refs = @(
  'System.dll',
  'System.Core.dll',
  'System.Drawing.dll',
  'System.Windows.Forms.dll',
  $ntwain
) | ForEach-Object { '/r:' + $_ }

$cscArgs = @('/nologo','/target:exe','/platform:x86','/codepage:65001','/optimize+',('/out:' + $out)) + $refs + @($src)
Write-Output 'compiling NtProbe...'
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "build failed (exit $LASTEXITCODE)" }

Copy-Item $ntwain (Join-Path $here 'NTwain.dll') -Force
$i = Get-Item $out
Write-Output ("build OK: {0}  {1:N0} bytes  {2:yyyy-MM-dd HH:mm:ss}" -f $i.Name, $i.Length, $i.LastWriteTime)
