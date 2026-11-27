# fix-integrity.ps1 - make the project folder (and everything under it) "Medium" integrity again
#
# Why: if this folder carries a Low mandatory integrity label, Windows starts EVERY exe from it at
# Low integrity. Then ScandTool cannot write C:\ProgramData\ScandAllPRO\public_profiles and cannot
# enumerate the TWAIN scanner (named pipes are blocked at low IL) -- the log says
#   [env] process integrity level: low (restricted) (0x1000)
# Re-run this script whenever that line comes back.
#
# Usage:  powershell -NoProfile -ExecutionPolicy Bypass -File tools\fix-integrity.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Write-Output "project folder: $root"
& icacls $root /setintegritylevel "(OI)(CI)M"
Write-Output 'done. Launch ScandTool again and check the [env] line in logs\tool.log (expect 0x2000 medium).'