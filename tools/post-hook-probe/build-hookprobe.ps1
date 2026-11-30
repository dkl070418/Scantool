# Build HookProbe.exe with the same toolchain as ScandTool (csc 4.0, x86, no NuGet).
# ASCII only on purpose: Windows PowerShell 5.1 mis-parses .ps1 files with CJK literals.
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc not found: $csc" }
Push-Location $here
try {
    & $csc /nologo /platform:x86 /codepage:65001 /target:exe /out:HookProbe.exe HookProbe.cs
    if ($LASTEXITCODE -ne 0) { throw "compile failed: $LASTEXITCODE" }
    $f = Get-Item HookProbe.exe
    'built {0} ({1:N0} bytes)' -f $f.Name, $f.Length
} finally { Pop-Location }
