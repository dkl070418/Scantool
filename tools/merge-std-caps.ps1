# merge-std-caps.ps1 - merge official TWAIN definitions into the machine-readable label table
#   Reads notes\_ref\std-caps.psv (id|label|values|status) and rewrites the matching rows in
#   notes\caps-labels.psv. Rows are matched by the leading id, so private caps are untouched.
#   Any id in std-caps.psv that is missing from caps-labels.psv is appended.
# Keep ASCII-only: PS 5.1 reads .ps1 as ANSI.
param(
  [string]$Labels = 'H:\Software\Scand\notes\caps-labels.psv',
  [string]$Patch  = 'H:\Software\Scand\notes\_ref\std-caps.psv'
)
$ErrorActionPreference = 'Stop'
$map = @{}
foreach ($line in Get-Content -LiteralPath $Patch -Encoding UTF8) {
  if ($line.Trim() -eq '' -or $line.StartsWith('#')) { continue }
  $p = $line.Split('|')
  if ($p.Length -lt 4) { continue }
  $map[$p[0].Trim()] = $line
}
$out = New-Object System.Collections.ArrayList
$seen = @{}
foreach ($line in Get-Content -LiteralPath $Labels -Encoding UTF8) {
  if ($line.StartsWith('#')) { [void]$out.Add($line); continue }
  if ($line.Trim() -eq '') { [void]$out.Add($line); continue }
  $id = $line.Split('|')[0].Trim()
  if ($map.ContainsKey($id)) {
    [void]$out.Add($map[$id])
    $seen[$id] = $true
  } else {
    [void]$out.Add($line)
  }
}
foreach ($k in $map.Keys) {
  if (-not $seen.ContainsKey($k)) { [void]$out.Add($map[$k]); Write-Output ('appended: ' + $k) }
}
[System.IO.File]::WriteAllLines($Labels, $out, (New-Object System.Text.UTF8Encoding($false)))
$rows = @($out | Where-Object { -not $_.StartsWith('#') -and $_.Trim() -ne '' })
Write-Output ('rows now: ' + $rows.Count)
$stat = @{}
foreach ($r in $rows) { $s = $r.Split('|')[3].Trim(); if ($stat.ContainsKey($s)) { $stat[$s]++ } else { $stat[$s] = 1 } }
foreach ($k in ($stat.Keys | Sort-Object)) { Write-Output ('  ' + $k + ': ' + $stat[$k]) }
