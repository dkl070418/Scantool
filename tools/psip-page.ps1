# psip-page.ps1 - switch the PaperStream IP driver dialog to a page (tree item) and dump its controls
#   -Index N     : 0-based index of the left tree item to click (see -List)
#   -List        : print the tree items with index and rect
#   -Dump        : dump every control on the visible page (type, name, range, value, rect)
# Notes:
#   The Qt tree item does NOT expose SelectionItemPattern, so a click is required.
#   Window must be foreground and pinned (tools\psip-window.ps1 -Place) or the click misses.
#   Keep this file ASCII-only: Windows PowerShell 5.1 reads .ps1 as ANSI and would garble CJK.
param(
  [string]$Title = 'PaperStream IP (TWAIN) - fi-7460',
  [int]$Index = -1,
  [switch]$List,
  [switch]$Dump
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class PsipPage {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint x,uint y,uint d,UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  public static void Click(int x,int y){
    SetCursorPos(x,y); System.Threading.Thread.Sleep(150);
    mouse_event(0x0002,0,0,0,UIntPtr.Zero); System.Threading.Thread.Sleep(80);
    mouse_event(0x0004,0,0,0,UIntPtr.Zero);
  }
}
'@
$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Title)
$w = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
if (-not $w) { Write-Output ('window not found: ' + $Title); exit 2 }

function Get-TreeItems($win) {
  $c = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::TreeItem)
  return $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, $c)
}

if ($List) {
  $items = Get-TreeItems $w
  $i = 0
  foreach ($it in $items) {
    $r = $it.Current.BoundingRectangle
    Write-Output ('[{0}] {1}  @{2},{3},{4}x{5}' -f $i, $it.Current.Name, [int]$r.X, [int]$r.Y, [int]$r.Width, [int]$r.Height)
    $i++
  }
  if ($Index -lt 0) { return }
}

if ($Index -ge 0) {
  [void][PsipPage]::SetForegroundWindow([IntPtr]$w.Current.NativeWindowHandle)
  Start-Sleep -Milliseconds 400
  $items = Get-TreeItems $w
  if ($Index -ge $items.Count) { Write-Output ('index out of range: ' + $Index); exit 3 }
  $it = $items[$Index]
  $r = $it.Current.BoundingRectangle
  $x = [int]($r.X + $r.Width / 2)
  $y = [int]($r.Y + $r.Height / 2)
  Write-Output ('click tree[' + $Index + '] "' + $it.Current.Name + '" at ' + $x + ',' + $y)
  [PsipPage]::Click($x, $y)
  Start-Sleep -Milliseconds 1000
}

if ($Dump) {
  $all = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($x in $all) {
    $c = $x.Current
    $t = $c.ControlType.ProgrammaticName.Replace('ControlType.', '')
    if ($t -eq 'TreeItem' -or $t -eq 'ListItem') { continue }
    $extra = ''
    try {
      $p = $x.GetCurrentPattern([System.Windows.Automation.RangeValuePattern]::Pattern)
      if ($p) { $extra += ' range=' + $p.Current.Minimum + '..' + $p.Current.Maximum + ' step=' + $p.Current.SmallChange + ' val=' + $p.Current.Value }
    } catch { }
    try {
      $p = $x.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
      if ($p) { $extra += ' value="' + $p.Current.Value + '"' }
    } catch { }
    try {
      $p = $x.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
      if ($p) { $extra += ' toggle=' + $p.Current.ToggleState }
    } catch { }
    try {
      $p = $x.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
      if ($p) { $extra += ' selected=' + $p.Current.IsSelected }
    } catch { }
    $r = $c.BoundingRectangle
    $rect = ''
    try { $rect = ('@{0},{1},{2}x{3}' -f [int]$r.X, [int]$r.Y, [int]$r.Width, [int]$r.Height) } catch { $rect = '@?' }
    $nm = $c.Name
    if ($nm.Length -gt 60) { $nm = $nm.Substring(0, 60) }
    Write-Output ('{0,-12} "{1}"{2}  {3}' -f $t, $nm, $extra, $rect)
  }
}
