# pairdiff.ps1 - diff two PaperStream setting-slot XML files, capability by capability
param(
  [Parameter(Mandatory=$true)][string]$A,
  [Parameter(Mandatory=$true)][string]$B,
  [string]$LabelA = 'A',
  [string]$LabelB = 'B'
)
$ErrorActionPreference = 'Stop'
$fts = 'C:\ProgramData\Fujitsu\iCube\FTS'

function Read-Caps([string]$path) {
  if (-not (Test-Path -LiteralPath $path)) { $path = Join-Path $fts $path }
  if (-not (Test-Path -LiteralPath $path)) { throw "not found: $path" }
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
    if ($v -eq '') {
      $mi = [regex]::Match($body, '<item>([^<]*)</item>')
      if ($mi.Success) {
        $ni = [regex]::Match($body, '<numItem>(\d+)</numItem>')
        $v = '[' + $mi.Groups[1].Value + ']'
        if ($ni.Success) { $v = 'n' + $ni.Groups[1].Value + $v }
      }
    }
    if ($h.ContainsKey($id)) { if ($h[$id] -ne $v) { $h[$id] = $h[$id] + ' | ' + $v } } else { $h[$id] = $v }
  }
  return $h
}

$A1 = Read-Caps $A
$B1 = Read-Caps $B
$keys = @($A1.Keys) + @($B1.Keys) | Sort-Object -Unique | Sort-Object { [int]$_ }
$lines = @()
foreach ($k in $keys) {
  $x = if ($A1.ContainsKey($k)) { $A1[$k] } else { '(none)' }
  $y = if ($B1.ContainsKey($k)) { $B1[$k] } else { '(none)' }
  if ($x -ne $y) { $lines += ('    cap {0,-7} {1,-18} -> {2}' -f $k, $x, $y) }
}
Write-Output ('=== ' + $LabelA + '  vs  ' + $LabelB + '   (' + $lines.Count + ' diffs) ===')
$lines | ForEach-Object { Write-Output $_ }
