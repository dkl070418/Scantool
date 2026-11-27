# psip-click.ps1 - click inside the PaperStream IP dialog by posting mouse messages to the Qt window
#   Qt widgets have no child HWNDs, so the click is posted to the top-level window with client coords
#   (WM_LBUTTONDOWN/UP + WM_MOUSEMOVE). This works even when the dialog is not the foreground window.
#   -X -Y are CLIENT coordinates of the dialog (same space as UIA rects once the window is at 0,0).
#   -Foreground : also try to bring the window to the front first (double click on title via PostMessage)
param(
  [string]$Title = 'PaperStream IP (TWAIN) - fi-7460',
  [int]$X = 0,
  [int]$Y = 0,
  [switch]$Foreground
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class PsipClick {
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string t);
  [DllImport("user32.dll")] public static extern IntPtr PostMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  public static IntPtr LP(int x, int y) { return (IntPtr)((y << 16) | (x & 0xFFFF)); }
  public static void Click(IntPtr h, int x, int y) {
    SendMessageW(h, 0x0200, IntPtr.Zero, LP(x, y));            // WM_MOUSEMOVE
    System.Threading.Thread.Sleep(60);
    SendMessageW(h, 0x0201, (IntPtr)1, LP(x, y));              // WM_LBUTTONDOWN (MK_LBUTTON)
    System.Threading.Thread.Sleep(80);
    SendMessageW(h, 0x0202, IntPtr.Zero, LP(x, y));            // WM_LBUTTONUP
  }
  public static string Info(IntPtr h) {
    RECT r; GetWindowRect(h, out r);
    return string.Format("hwnd=0x{0:X} rect=({1},{2})-({3},{4}) foreground={5}",
      h.ToInt64(), r.L, r.T, r.R, r.B, GetForegroundWindow() == h);
  }
}
'@
$h = [PsipClick]::FindWindowW($null, $Title)
if ($h -eq [IntPtr]::Zero) { Write-Output ('window not found: ' + $Title); exit 2 }
Write-Output ([PsipClick]::Info($h))
if ($Foreground) {
  [void][PsipClick]::ShowWindow($h, 5)
  [void][PsipClick]::SetForegroundWindow($h)
  Start-Sleep -Milliseconds 400
  Write-Output ([PsipClick]::Info($h))
}
[PsipClick]::Click($h, $X, $Y)
Write-Output ('posted click at client ' + $X + ',' + $Y)
