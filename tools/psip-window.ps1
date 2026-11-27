# psip-window.ps1 - pin the PaperStream IP (TWAIN) driver dialog to a fixed position/size
#   -Place    : move + resize to a fixed rect (default 0,0 760x1010)
#   -Rect "x,y,w,h"
#   -Show     : just print current rect
# Purpose: clicking by UIA coordinates is only safe when the window is where we expect it.
#          Without this, a moved/resized dialog makes clicks land outside (e.g. on the taskbar).
param(
  [switch]$Place,
  [switch]$Show,
  [string]$Rect = '0,0,760,1010'
)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices;
public class PSIPW {
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string t);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowExW(IntPtr p, IntPtr a, string c, string t);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  public delegate bool EnumProc(IntPtr h, IntPtr l);

  // Qt windows are top-level with class Qt5QWindowIcon; find by title prefix
  public static IntPtr Find() {
    IntPtr found = IntPtr.Zero;
    EnumWindows(delegate(IntPtr h, IntPtr l) {
      StringBuilder t = new StringBuilder(512);
      GetWindowTextW(h, t, 512);
      if (t.ToString().StartsWith("PaperStream IP (TWAIN)")) { found = h; return false; }
      return true;
    }, IntPtr.Zero);
    return found;
  }
  public static string Info(IntPtr h) {
    StringBuilder t = new StringBuilder(512); GetWindowTextW(h, t, 512);
    StringBuilder c = new StringBuilder(256); GetClassNameW(h, c, 256);
    RECT r; GetWindowRect(h, out r);
    return string.Format("hwnd=0x{0:X} cls={1} title=\"{2}\" rect=({3},{4})-({5},{6}) size={7}x{8}",
      h.ToInt64(), c, t, r.L, r.T, r.R, r.B, r.R - r.L, r.B - r.T);
  }
}
'@

$h = [PSIPW]::Find()
if ($h -eq [IntPtr]::Zero) { Write-Output 'PaperStream IP (TWAIN) window not found'; exit 2 }

if ($Place) {
  $p = $Rect.Split(',')
  $x = [int]$p[0]; $y = [int]$p[1]; $w = [int]$p[2]; $hh = [int]$p[3]
  # SWP_NOZORDER(0x4) | SWP_SHOWWINDOW(0x40)
  [void][PSIPW]::SetWindowPos($h, [IntPtr]::Zero, $x, $y, $w, $hh, 0x44)
  Start-Sleep -Milliseconds 400
  [void][PSIPW]::SetForegroundWindow($h)
  Start-Sleep -Milliseconds 300
  Write-Output ('placed -> ' + [PSIPW]::Info($h))
} else {
  Write-Output ([PSIPW]::Info($h))
}
