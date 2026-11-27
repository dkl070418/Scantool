# build.ps1 - build tools\twain-probe\TwainProbe.exe (x86 console, no ScandAll dependency)
# ASCII only: PS 5.1 reads scripts as ANSI, so no Chinese literals here.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$root = Split-Path (Split-Path $here -Parent) -Parent
if (-not (Test-Path (Join-Path $root 'src\ScandTool.cs'))) { $root = 'H:\Software\Scand' }

$src  = Join-Path $here 'TwainProbe.cs'
$out  = Join-Path $here 'TwainProbe.exe'
$csc  = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc" }

$refs = @(
  'System.dll',
  'System.Core.dll',
  'System.Drawing.dll',
  'System.Windows.Forms.dll'
) | ForEach-Object { '/r:' + $_ }

$args_ = @('/nologo','/target:exe','/platform:x86','/codepage:65001','/optimize+',('/out:' + $out)) + $refs + @($src)
Write-Output 'compiling TwainProbe...'
& $csc @args_
if ($LASTEXITCODE -ne 0) { throw "build failed (exit $LASTEXITCODE)" }

# ship the capability template next to the probe (its default --dsi)
$tpl = Join-Path $root 'template\base.dsi'
if (Test-Path $tpl) { Copy-Item $tpl (Join-Path $here 'base.dsi') -Force }

$i = Get-Item $out
Write-Output ("build OK: {0}  {1:N0} bytes  {2:yyyy-MM-dd HH:mm:ss}" -f $i.Name, $i.Length, $i.LastWriteTime)
