# cmp-slot-template.ps1 - compare a setting slot against the ScandTool template baseline
param(
  [string]$Slots = 'FTS_EX000004.xml,FTS_EX000014.xml,FTS_EX000018.xml'
)
$ErrorActionPreference = 'Stop'
$fts = 'C:\ProgramData\Fujitsu\iCube\FTS'
$tpl = 'H:\Software\Scand\template\base.dsi'

function Read-Caps([string]$path) {
  $txt = Get-Content -LiteralPath $path -Raw -Encoding UTF8
  $h = @{}
  foreach ($m in [regex]::Matches($txt, '<capability>(.*?)</capability>')) {
    $body = $m.Groups[1].Value
    $nm = [regex]::Match($body, '<name>(\d+)</name>')
    if (-not $nm.Success) { continue }
    $id = $nm.Groups[1].Value
    $v = ''
    $mv = [regex]::Match($body, '<value>(-?\d+)</value>'); if ($mv.Success) { $v = $mv.Groups[1].Value }
    if ($v -eq '') { $mw = [regex]::Match($body, '<whole>(-?\d+)</whole>'); if ($mw.Success) { $v = $mw.Groups[1].Value } }
    if ($v -eq '') { $mi = [regex]::Match($body, '<item>([^<]*)</item>'); if ($mi.Success) { $v = '[' + $mi.Groups[1].Value + ']' } }
    if ($h.ContainsKey($id)) { if ($h[$id] -ne $v) { $h[$id] = $h[$id] + ' | ' + $v } } else { $h[$id] = $v }
  }
  return $h
}

$T = Read-Caps $tpl
foreach ($name in $Slots.Split(',')) {
  $path = Join-Path $fts $name
  if (-not (Test-Path $path)) { Write-Output ('missing: ' + $path); continue }
  $S = Read-Caps $path
  $keys = @($T.Keys) + @($S.Keys) | Sort-Object -Unique | Sort-Object { [int]$_ }
  $lines = @()
  foreach ($k in $keys) {
    $x = if ($T.ContainsKey($k)) { $T[$k] } else { '(none)' }
    $y = if ($S.ContainsKey($k)) { $S[$k] } else { '(none)' }
    if ($x -ne $y) { $lines += ('    cap {0,-7} tpl={1,-16} slot={2}' -f $k, $x, $y) }
  }
  Write-Output ('=== ' + $name + ' vs template  (' + $lines.Count + ' diffs) ===')
  $lines | ForEach-Object { Write-Output $_ }
  Write-Output ''
}
