# snap-ui.ps1 - capture a window bitmap with PrintWindow (works even if the window is partly covered)
#   -ProcName ScandTool   : process whose main window to capture
#   -Out C:\path.png      : output file
#   -Scale 2              : upscale factor for easier reading
param(
  [string]$ProcName = 'ScandTool',
  [string]$Out = 'H:\Software\Scand\logs\_ui.png',
  [int]$Scale = 1,
  [long]$Hwnd = 0
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -ReferencedAssemblies 'System.Drawing' -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class Snap {
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  public static string Size(IntPtr h) {
    RECT r; GetWindowRect(h, out r);
    return (r.R - r.L) + "x" + (r.B - r.T) + "@" + r.L + "," + r.T;
  }
  public static bool Shot(IntPtr h, string path, int scale) {
    RECT r; GetWindowRect(h, out r);
    int w = r.R - r.L, hh = r.B - r.T;
    if (w <= 0 || hh <= 0) return false;
    using (var bmp = new System.Drawing.Bitmap(w, hh)) {
      using (var g = System.Drawing.Graphics.FromImage(bmp)) {
        IntPtr hdc = g.GetHdc();
        bool ok = PrintWindow(h, hdc, 2);
        g.ReleaseHdc(hdc);
        if (!ok) return false;
      }
      if (scale != 1) {
        using (var big = new System.Drawing.Bitmap(w * scale, hh * scale)) {
          using (var g2 = System.Drawing.Graphics.FromImage(big)) {
            g2.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g2.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g2.DrawImage(bmp, new System.Drawing.Rectangle(0, 0, big.Width, big.Height));
          }
          big.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        }
      } else {
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
      }
    }
    return true;
  }
}
'@
$p = Get-Process -Name $ProcName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $p) { Write-Output ('process not found: ' + $ProcName); exit 2 }
$h = $p.MainWindowHandle
if ($Hwnd -ne 0) { $h = [IntPtr]$Hwnd }
Write-Output ('window ' + [Snap]::Size($h))
if ([Snap]::Shot($h, $Out, $Scale)) { Write-Output ('saved ' + $Out) } else { Write-Output 'PrintWindow failed'; exit 3 }
