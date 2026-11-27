# hold-hotkey.ps1 - occupy a global hotkey from another process (for testing conflict detection)
param([string]$Combo = 'Ctrl+Alt+F9', [int]$Seconds = 40)
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class OccupyHk {
  [DllImport("user32.dll", SetLastError=true)] public static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, System.Text.StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, System.Text.StringBuilder s, int n);
}
'@
function Vk([string]$n) {
  switch ($n.ToLower()) {
    'ctrl' { return 0x11 } 'alt' { return 0x12 } 'shift' { return 0x10 }
    default {
      if ($n -match '^F(\d+)$') { return 0x70 + [int]$Matches[1] - 1 }
      if ($n.Length -eq 1) { return [int][char]([char]::ToUpper($n)) }
      throw "bad key $n"
    }
  }
}
$parts = $Combo.Split('+')
$mods = 0
for ($i = 0; $i -lt $parts.Length - 1; $i++) {
  switch ($parts[$i].Trim().ToLower()) { 'ctrl' { $mods = $mods -bor 0x0002 } 'alt' { $mods = $mods -bor 0x0001 } 'shift' { $mods = $mods -bor 0x0004 } }
}
$vkKey = Vk $parts[$parts.Length - 1].Trim()
$f = New-Object System.Windows.Forms.Form
$null = $f.Handle      # force handle creation
$ok = [OccupyHk]::RegisterHotKey($f.Handle, 0x7001, [uint32]$mods, [uint32]$vkKey)
Write-Output ("occupy {0}: {1}" -f $Combo, $(if ($ok) { 'OK' } else { 'FAILED' }))
if (-not $ok) { exit 1 }
$deadline = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $deadline) {
  [System.Windows.Forms.Application]::DoEvents()
  Start-Sleep -Milliseconds 100
}
Write-Output 'released'
