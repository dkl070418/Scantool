# psip-scan-rows.ps1 - find which tree row (client Y) opens which page, by clicking each candidate Y
#   Prints "y=<clientY> title=<page title>" for a sweep of Y positions.
#   Qt tree items expose no SelectionItemPattern, so we post WM_LBUTTONDOWN/UP to the dialog window.
param(
  [string]$Title = 'PaperStream IP (TWAIN) - fi-7460',
  [int]$X = 198,
  [int]$From = 100,
  [int]$To = 940,
  [int]$Step = 25
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class PsipRows {
  [DllImport("user32.dll")] public static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  public static IntPtr LP(int x, int y) { return (IntPtr)((y << 16) | (x & 0xFFFF)); }
  public static void Click(IntPtr h, int x, int y) {
    SendMessageW(h, 0x0200, IntPtr.Zero, LP(x, y)); System.Threading.Thread.Sleep(50);
    SendMessageW(h, 0x0201, (IntPtr)1, LP(x, y));   System.Threading.Thread.Sleep(80);
    SendMessageW(h, 0x0202, IntPtr.Zero, LP(x, y));
  }
}
'@
$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $Title)
$w = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
if (-not $w) { Write-Output ('window not found: ' + $Title); exit 2 }
$h = [IntPtr]$w.Current.NativeWindowHandle
$r = New-Object PsipRows+RECT
[void][PsipRows]::GetWindowRect($h, [ref]$r)
Write-Output ('window rect = ' + $r.L + ',' + $r.T + ' - ' + $r.R + ',' + $r.B)

$textCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
for ($y = $From; $y -le $To; $y += $Step) {
  [PsipRows]::Click($h, $X, $y)
  Start-Sleep -Milliseconds 550
  $texts = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $textCond)
  $title = ''
  foreach ($t in $texts) {
    $b = $t.Current.BoundingRectangle
    if ($b.Y -ge 70 -and $b.Y -lt 100 -and $t.Current.Name -ne '') { $title = $t.Current.Name; break }
  }
  Write-Output ('y=' + $y + '  page=' + $title)
}
