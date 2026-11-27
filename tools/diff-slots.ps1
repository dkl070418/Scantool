# diff-slots.ps1 - pairwise diff of PaperStream setting slots (ASCII code, Chinese only in data)
$ErrorActionPreference = 'Stop'
$fts = 'C:\ProgramData\Fujitsu\iCube\FTS'

function Read-Slot([string]$path) {
  $txt = Get-Content -LiteralPath $path -Raw -Encoding UTF8
  $h = @{}
  $ms = [regex]::Matches($txt, '<capability>(.*?)</capability>')
  foreach ($m in $ms) {
    $body = $m.Groups[1].Value
    $nm = [regex]::Match($body, '<name>(\d+)</name>')
    if (-not $nm.Success) { continue }
    $id = $nm.Groups[1].Value
    $v = ''
    $mv = [regex]::Match($body, '<value>(-?\d+)</value>')
    if ($mv.Success) { $v = $mv.Groups[1].Value }
    if ($v -eq '') {
      $mw = [regex]::Match($body, '<whole>(-?\d+)</whole>')
      if ($mw.Success) { $v = $mw.Groups[1].Value }
    }
    if ($v -eq '') {
      $mi = [regex]::Match($body, '<item>([^<]*)</item>')
      if ($mi.Success) { $v = '[' + $mi.Groups[1].Value + ']' }
    }
    if ($h.ContainsKey($id)) {
      if ($h[$id] -ne $v) { $h[$id] = $h[$id] + ' | ' + $v }
    } else {
      $h[$id] = $v
    }
  }
  return $h
}

$pairs = @(
  @('FTS_EX000002.xml', 'FTS_EX000004.xml', 'margin-repair OFF', 'margin-repair ON'),
  @('FTS_EX000005.xml', 'FTS_EX000006.xml', 'padding OFF', 'padding ON'),
  @('FTS_EX000006.xml', 'FTS_EX000012.xml', 'padding ON', 'padding ON + 2mm all sides'),
  @('FTS_EX000013.xml', 'FTS_EX000014.xml', 'punch-hole OFF', 'punch-hole ON'),
  @('FTS_EX000015.xml', 'FTS_EX000016.xml', 'fill:white', 'fill:background'),
  @('FTS_EX000017.xml', 'FTS_EX000018.xml', 'mode:standard', 'mode:advanced')
)

foreach ($p in $pairs) {
  $fa = Join-Path $fts $p[0]
  $fb = Join-Path $fts $p[1]
  if (-not (Test-Path $fa)) { Write-Output ("missing: " + $fa); continue }
  if (-not (Test-Path $fb)) { Write-Output ("missing: " + $fb); continue }
  $A = Read-Slot $fa
  $B = Read-Slot $fb
  $keys = @($A.Keys) + @($B.Keys) | Sort-Object -Unique | Sort-Object { [int]$_ }
  $lines = @()
  foreach ($k in $keys) {
    $x = if ($A.ContainsKey($k)) { $A[$k] } else { '(none)' }
    $y = if ($B.ContainsKey($k)) { $B[$k] } else { '(none)' }
    if ($x -ne $y) { $lines += ('    cap {0,-7} {1,-14} -> {2}' -f $k, $x, $y) }
  }
  Write-Output ('=== ' + $p[2] + '  vs  ' + $p[3] + '   (' + $lines.Count + ' diffs) ===')
  $lines | ForEach-Object { Write-Output $_ }
  Write-Output ''
}
