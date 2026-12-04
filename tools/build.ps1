# build.ps1 - rebuild ScandTool.exe from src\*.cs (ASCII only, no Chinese literals)
# Requires: .NET Framework 4.x csc.exe (x86). Output: <repo root>\ScandTool.exe (root = parent of tools\)
#
# NTwain.dll (MIT, TWAIN library) is referenced at compile time AND embedded as a resource,
# so the shipped exe stays a single file (Program.ResolveEmbeddedAssembly loads it from memory).
$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
if (-not (Test-Path (Join-Path $root 'src\ScandTool.cs'))) { $root = 'H:\Software\Scand' }
$srcMain = Join-Path $root 'src\ScandTool.cs'
$srcTwain = Join-Path $root 'src\TwainEngine.cs'
$out  = Join-Path $root 'ScandTool.exe'
$csc  = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
$ntwain = 'D:\TOOLS\embedded\dotnet\ntwain\extract-3.1.0\lib\net40-client\NTwain.dll'

if (-not (Test-Path $csc)) { throw "csc.exe not found: $csc" }
if (-not (Test-Path $srcMain)) { throw "source not found: $srcMain" }
if (-not (Test-Path $srcTwain)) { throw "source not found: $srcTwain" }
if (-not (Test-Path $ntwain)) { throw "NTwain.dll not found: $ntwain  (run tools\twain-probe\build-ntprobe.ps1 once, see README)" }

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
  'System.ServiceProcess.dll',
  'C:\Windows\Microsoft.NET\Framework\v4.0.30319\WPF\UIAutomationClient.dll',
  'C:\Windows\Microsoft.NET\Framework\v4.0.30319\WPF\UIAutomationTypes.dll',
  $ntwain
) | ForEach-Object { '/r:' + $_ }

$res = @('/resource:' + $ntwain + ',NTwain.dll')
$tplDsi = Join-Path $root 'template\base.dsi'
$tplIni = Join-Path $root 'template\base.ini'
if (Test-Path $tplDsi) { $res += '/resource:' + $tplDsi + ',tpl_base.dsi' }
if (Test-Path $tplIni) { $res += '/resource:' + $tplIni + ',tpl_base.ini' }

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
 ) + $refs + $icoArgs + @($res) + @($srcMain) + @($srcTwain)

Write-Output 'compiling...'
$log = & $csc @cscArgs 2>&1
$code = $LASTEXITCODE
$log | ForEach-Object { Write-Output $_ }

if ($code -ne 0) { throw "build failed (exit $code)" }
if (-not (Test-Path $out)) { throw 'build produced no output' }

# 32-bit exe: set LARGE_ADDRESS_AWARE (IMAGE_FILE_LARGE_ADDRESS_AWARE, 0x0020 in DllCharacteristics)
# so the process gets 4 GB of user address space on 64-bit Windows instead of 2 GB.
# Needed because "memory buffer" holds tens of MB per page (A3@300 TIFF ~20 MB, DIB 52 MB);
# without it GDI+ throws "A generic error occurred" once the 2 GB space fragments.
# (tools\set-laa.py does the same thing; this keeps build.ps1 self-contained.)
function Set-Laa([string]$path) {
  $fs = [System.IO.File]::Open($path, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
  try {
    $br = New-Object System.IO.BinaryReader($fs)
    $fs.Position = 0x3C
    $pe = $br.ReadInt32()
    $fs.Position = $pe + 0x16
    $chars = $br.ReadUInt16()
    if (($chars -band 0x0020) -ne 0) { Write-Output 'LAA: already set'; return }
    $fs.Position = $pe + 0x16
    $bw = New-Object System.IO.BinaryWriter($fs)
    $bw.Write([uint16]($chars -bor 0x0020))
    $bw.Flush()
    Write-Output 'LAA: set (4 GB address space)'
  } finally { $fs.Close() }
}
Set-Laa $out

$i = Get-Item $out
Write-Output ("build OK: {0}  {1:N0} bytes  {2:yyyy-MM-dd HH:mm:ss}" -f $i.Name, $i.Length, $i.LastWriteTime)
