# psip-goto.ps1 - open a page in the PaperStream IP dialog tree by its caption, then dump the page
#   -Name <caption>   : tree item caption, e.g. the one for the color-removal page
#   -Dump             : dump the controls of the page after switching
#   -List             : list tree items first
# How it works:
#   1. tick the "expand all" checkbox so every sub page is in the tree
#   2. wheel the tree back to the top
#   3. click the target row: Qt has no child HWND, so WM_LBUTTON* is posted to the dialog window,
#      and CLIENT y = UIA y - 31 (the window rect includes the 31 px title bar; calibrated on the
#      expand-all checkbox)
#   4. verify the page caption really changed, retry a couple of times
# Keep ASCII-only: Windows PowerShell 5.1 reads .ps1 as ANSI.
param(
  [string]$Title = 'PaperStream IP (TWAIN) - fi-7460',
  [string]$Name,
  [switch]$List,
  [switch]$Dump
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class PsipGoto {
  [DllImport("user32.dll")] public static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
  public static IntPtr LP(int x, int y) { return (IntPtr)((y << 16) | (x & 0xFFFF)); }
  public static void Click(IntPtr h, int x, int y) {
    SendMessageW(h, 0x0200, IntPtr.Zero, LP(x, y)); System.Threading.Thread.Sleep(50);
    SendMessageW(h, 0x0201, (IntPtr)1, LP(x, y));   System.Threading.Thread.Sleep(90);
    SendMessageW(h, 0x0202, IntPtr.Zero, LP(x, y));
  }
  public static void Wheel(IntPtr h, int sx, int sy, int delta) {
    SendMessageW(h, 0x020A, (IntPtr)((delta << 16) & unchecked((int)0xFFFF0000)), LP(sx, sy));
  }
  public static void Key(IntPtr h, int vk) {
    SendMessageW(h, 0x0100, (IntPtr)vk, (IntPtr)1);
    System.Threading.Thread.Sleep(40);
    SendMessageW(h, 0x0101, (IntPtr)vk, (IntPtr)unchecked((int)0xC0000001));
  }
}
'@
$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Title)
$w = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
if (-not $w) { Write-Output ('window not found: ' + $Title); exit 2 }
$h = [IntPtr]$w.Current.NativeWindowHandle

function Get-TreeItems {
  $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::TreeItem)
  return $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $c)
}
function Get-PageTitle {
  $tc = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
  $ts = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $tc)
  foreach ($x in $ts) {
    $b = $x.Current.BoundingRectangle
    if ($b.Y -ge 70 -and $b.Y -lt 100 -and $x.Current.Name -ne '') { return $x.Current.Name }
  }
  return '?'
}

# 1. expand all
$cb = $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, (New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::CheckBox)))
if ($cb) {
  $tp = $cb.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
  if ($tp.Current.ToggleState -ne [System.Windows.Automation.ToggleState]::On) {
    $r = $cb.Current.BoundingRectangle
    [PsipGoto]::Click($h, [int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2) - 31)
    Start-Sleep -Milliseconds 800
    Write-Output ('expand all -> ' + $tp.Current.ToggleState)
  }
}

# 2. wheel the tree to the top
for ($i = 0; $i -lt 15; $i++) { [PsipGoto]::Wheel($h, 200, 400, 120); Start-Sleep -Milliseconds 100 }
Start-Sleep -Milliseconds 500

if ($List) {
  $items = Get-TreeItems
  $i = 0
  foreach ($it in $items) {
    $r = $it.Current.BoundingRectangle
    Write-Output ('[{0}] {1}  uiaY={2}' -f $i, $it.Current.Name, [int]$r.Y)
    $i++
  }
}
if (-not $Name) { return }

# 3. click the target row
$done = $false
for ($try = 0; $try -lt 4 -and -not $done; $try++) {
  $items = Get-TreeItems
  $hit = $null
  foreach ($it in $items) { if ($it.Current.Name -eq $Name) { $hit = $it; break } }
  if (-not $hit) { Write-Output ('tree item not found: ' + $Name); exit 3 }
  $r = $hit.Current.BoundingRectangle
  $cx = [int]($r.X + $r.Width / 2)
  $cy = [int]($r.Y + $r.Height / 2) - 31
  [PsipGoto]::Click($h, $cx, $cy)
  Start-Sleep -Milliseconds 900
  $now = Get-PageTitle
  Write-Output ('click "' + $Name + '" at client ' + $cx + ',' + $cy + ' -> page=' + $now)
  if ($now -eq $Name) { $done = $true }
  else { for ($i = 0; $i -lt 4; $i++) { [PsipGoto]::Wheel($h, 200, 400, 120); Start-Sleep -Milliseconds 100 } }
}

if ($Dump) {
  $all = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($x in $all) {
    $c = $x.Current
    $t = $c.ControlType.ProgrammaticName.Replace('ControlType.', '')
    if ($t -eq 'TreeItem' -or $t -eq 'ListItem') { continue }
    $nm = $c.Name
    if ($nm -eq '') { continue }
    $extra = ''
    try { $p = $x.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern); if ($p) { $extra += ' range=' + $p.Current.Minimum + '..' + $p.Current.Maximum + ' step=' + $p.Current.SmallChange + ' val=' + $p.Current.Value } } catch { }
    try { $p = $x.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern); if ($p) { $extra += ' value="' + $p.Current.Value + '"' } } catch { }
    try { $p = $x.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern); if ($p) { $extra += ' toggle=' + $p.Current.ToggleState } } catch { }
    try { $p = $x.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern); if ($p) { $extra += ' selected=' + $p.Current.IsSelected } } catch { }
    $rect = '@?'
    try { $rr = $c.BoundingRectangle; $rect = ('@' + [int]$rr.X + ',' + [int]$rr.Y) } catch { }
    if ($nm.Length -gt 60) { $nm = $nm.Substring(0, 60) }
    Write-Output ('{0,-12} "{1}"{2}  {3}' -f $t, $nm, $extra, $rect)
  }
}
