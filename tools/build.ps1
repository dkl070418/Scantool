# build.ps1 - rebuild ScandTool.exe from src\ScandTool.cs (ASCII only, no Chinese literals)
# Requires: .NET Framework 4.x csc.exe (x86). Output: <repo root>\ScandTool.exe (root = parent of tools\)
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
if (-not (Test-Path (Join-Path $root 'src\ScandTool.cs'))) { $root = 'H:\Software\Scand' }
$src  = Join-Path $root 'src\ScandTool.cs'
$out  = Join-Path $root 'ScandTool.exe'
$csc  = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'

if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc" }
if (-not (Test-Path $src)) { throw "source not found: $src" }

# keep a copy of the previous binary
if (Test-Path $out) {
  $bak = Join-Path $root ('backup\ScandTool-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.exe')
  New-Item -ItemType Directory -Path (Split-Path $bak) -Force | Out-Null
  Copy-Item $out $bak -Force
  Write-Output "previous binary backed up: $bak"
}

$refs = @(
  'System.dll',
  'System.Core.dll',
  'System.Xml.dll',
  'System.Drawing.dll',
  'System.Windows.Forms.dll',
  'C:\Windows\Microsoft.NET\Framework\v4.0.30319\WPF\UIAutomationClient.dll',
  'C:\Windows\Microsoft.NET\Framework\v4.0.30319\WPF\UIAutomationTypes.dll'
) | ForEach-Object { '/r:' + $_ }

$ico = Join-Path $root 'icon\scantool.ico'
$icoArgs = @()
if (Test-Path $ico) { $icoArgs = @('/win32icon:' + $ico) } else { Write-Output 'no icon found, building without icon' }

$cscArgs = @(
  '/nologo',
  '/target:winexe',
  '/platform:x86',
  '/codepage:65001',
  '/optimize+',
  ('/out:' + $out)
 ) + $refs + $icoArgs + @($src)

Write-Output 'compiling...'
$log = & $csc @cscArgs 2>&1
$code = $LASTEXITCODE
$log | ForEach-Object { Write-Output $_ }

if ($code -ne 0) { throw "build failed (exit $code)" }
if (-not (Test-Path $out)) { throw 'build produced no output' }

$i = Get-Item $out
Write-Output ("build OK: {0}  {1:N0} bytes  {2:yyyy-MM-dd HH:mm:ss}" -f $i.Name, $i.Length, $i.LastWriteTime)
