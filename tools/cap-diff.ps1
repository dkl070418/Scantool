# cap-diff.ps1 - diff PaperStream IP capability files and print the differences with Chinese labels
#
#   -A <ref>        reference side (required)
#   -B <ref>        other side (default: template)
#   -All            also print identical caps
#   -Labels <path>  label table (default: notes\caps-labels.psv)
#
# <ref> can be:
#   005 / 15 / FTS_EX000005.xml  -> C:\ProgramData\Fujitsu\iCube\FTS\<file>
#   base | template              -> H:\Software\Scand\template\base.dsi
#   live                         -> %LOCALAPPDATA%\Fujitsu\iCube\FJIC4800.xml
#   anything else                -> treated as a file path
#
# Usage examples:
#   cap-diff.ps1 -A 002 -B 005          # what differs between two saved driver slots
#   cap-diff.ps1 -A base -B 014         # what a slot changes versus the scan template
#   cap-diff.ps1 -A 014                 # same, -B defaults to template
#
# Keep this file ASCII-only: Windows PowerShell 5.1 reads .ps1 as ANSI and would garble CJK.
# Chinese names come from the label table, which is read explicitly as UTF-8.
param(
  [Parameter(Mandatory = $true)][string]$A,
  [string]$B = 'base',
  [switch]$All,
  [string]$Labels = 'H:\Software\Scand\notes\caps-labels.psv'
)
$ErrorActionPreference = 'Stop'
$FtsDir = 'C:\ProgramData\Fujitsu\iCube\FTS'
$Tmpl   = 'H:\Software\Scand\template\base.dsi'
$Live   = Join-Path $env:LOCALAPPDATA 'Fujitsu\iCube\FJIC4800.xml'

function Resolve-Ref([string]$ref) {
  $r = $ref.Trim()
  if ($r -eq 'base' -or $r -eq 'template') { return $Tmpl }
  if ($r -eq 'live') { return $Live }
  if ($r -match '^\d{1,6}$') {
    $n = [int]$r
    return (Join-Path $FtsDir ('FTS_EX{0:D6}.xml' -f $n))
  }
  if ($r -notmatch '[\\/:]') { return (Join-Path $FtsDir $r) }
  return $r
}

# Parse one capability file into an ordered map: id -> list of value strings (document order)
function Read-Caps([string]$path) {
  if (-not (Test-Path -LiteralPath $path)) { throw ('file not found: ' + $path) }
  $txt = Get-Content -LiteralPath $path -Raw -Encoding UTF8
  $map = @{}
  $order = New-Object System.Collections.ArrayList
  foreach ($m in [regex]::Matches($txt, '<capability>(.*?)</capability>')) {
    $body = $m.Groups[1].Value
    $nm = [regex]::Match($body, '<name>(\d+)</name>')
    if (-not $nm.Success) { continue }
    $id = $nm.Groups[1].Value

    $val = $null
    # FIX32: <whole>n</whole><frac>f</frac>
    $mw = [regex]::Match($body, '<whole>(-?\d+)</whole>\s*<frac>(-?\d+)</frac>')
    if ($mw.Success) {
      $val = $mw.Groups[1].Value + '.' + $mw.Groups[2].Value
    }
    # FRAME: top/bottom/left/right
    if ($val -eq $null -and $body -match '<top>') {
      $fr = [regex]::Matches($body, '<(top|bottom|left|right)><whole>(-?\d+)</whole><frac>(-?\d+)</frac></\1>')
      if ($fr.Count -gt 0) {
        $parts = @()
        foreach ($f in $fr) { $parts += ($f.Groups[2].Value + '.' + $f.Groups[3].Value) }
        $val = '[' + ($parts -join ',') + ']'
      } else { $val = '[frame]' }
    }
    # ARRAY: <numItem>n</numItem><item>..</item>
    if ($val -eq $null -and $body -match '<item>') {
      $mi = [regex]::Match($body, '<item>([^<]*)</item>')
      if ($mi.Success) { $val = '[' + $mi.Groups[1].Value.TrimEnd(',') + ']' } else { $val = '[array]' }
    }
    # plain value (number or string)
    if ($val -eq $null) {
      $mv = [regex]::Match($body, '<value>([^<]*)</value>')
      if ($mv.Success) { $val = $mv.Groups[1].Value } else { $val = '(empty)' }
    }

    if (-not $map.ContainsKey($id)) {
      $map[$id] = New-Object System.Collections.ArrayList
      [void]$order.Add($id)
    }
    [void]$map[$id].Add($val)
  }
  return @{ Map = $map; Order = $order }
}

function Show-Side($caps) {
  # collapse repeated occurrences: most caps appear once per camera-side section with the same value
  $uniq = @()
  foreach ($v in $caps) { if ($uniq -notcontains $v) { $uniq += $v } }
  return ($uniq -join ' | ')
}

$labelMap = @{}
$statusMap = @{}
if (Test-Path -LiteralPath $Labels) {
  foreach ($line in Get-Content -LiteralPath $Labels -Encoding UTF8) {
    if ($line.StartsWith('#')) { continue }
    $p = $line.Split('|')
    if ($p.Length -lt 2) { continue }
    $labelMap[$p[0].Trim()] = $p[1].Trim()
    if ($p.Length -ge 4) { $statusMap[$p[0].Trim()] = $p[3].Trim() }
  }
}

$pa = Resolve-Ref $A
$pb = Resolve-Ref $B
if (-not (Test-Path -LiteralPath $pa)) { Write-Output ('ref A not found: ' + $pa); exit 2 }
if (-not (Test-Path -LiteralPath $pb)) { Write-Output ('ref B not found: ' + $pb); exit 2 }

$ca = Read-Caps $pa
$cb = Read-Caps $pb

Write-Output ('A = ' + $pa)
Write-Output ('B = ' + $pb)
Write-Output '    FIX32 shown as whole.frac (frac is /65536, NOT a decimal); arrays as [a,b,...]'
Write-Output ''

$ids = @($ca.Map.Keys) + @($cb.Map.Keys) | Sort-Object -Unique | Sort-Object { [int]$_ }
$rows = @()
foreach ($id in $ids) {
  $va = if ($ca.Map.ContainsKey($id)) { Show-Side $ca.Map[$id] } else { '(none)' }
  $vb = if ($cb.Map.ContainsKey($id)) { Show-Side $cb.Map[$id] } else { '(none)' }
  if (-not $All -and $va -eq $vb) { continue }
  $lab = if ($labelMap.ContainsKey($id)) { $labelMap[$id] } else { '(no label)' }
  $st  = if ($statusMap.ContainsKey($id)) { $statusMap[$id] } else { '?' }
  $rows += [pscustomobject]@{ Cap = $id; Label = $lab; Status = $st; A = $va; B = $vb }
}

if ($rows.Count -eq 0) {
  Write-Output 'no difference'
  exit 0
}
Write-Output ('--- ' + $rows.Count + ' difference(s) ---')
foreach ($r in $rows) {
  Write-Output ('  cap {0,-6} [{1}] {2}   A={3}   B={4}' -f $r.Cap, $r.Status, $r.Label, $r.A, $r.B)
}
