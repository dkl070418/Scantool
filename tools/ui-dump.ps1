# ui-dump.ps1 - enumerate top-level windows and child controls (ASCII only)
param(
  [int]$Pid_ = 0,
  [string]$TitleLike = '',
  [switch]$All,
  [switch]$IncludeInvisible
)
$ErrorActionPreference = 'SilentlyContinue'

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public class W32D {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, StringBuilder l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr h);
  [DllImport("user32.dll")] public static extern int GetDlgCtrlID(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }

  public static List<IntPtr> Tops() {
    List<IntPtr> r = new List<IntPtr>();
    EnumWindows(delegate(IntPtr h, IntPtr l) { r.Add(h); return true; }, IntPtr.Zero);
    return r;
  }
  public static List<IntPtr> Kids(IntPtr p) {
    List<IntPtr> r = new List<IntPtr>();
    EnumChildWindows(p, delegate(IntPtr h, IntPtr l) { r.Add(h); return true; }, IntPtr.Zero);
    return r;
  }
  public static string Txt(IntPtr h) { StringBuilder s = new StringBuilder(512); if (SendMessage(h, 0x000D, (IntPtr)512, s) == IntPtr.Zero) { GetWindowTextW(h, s, 512); } return s.ToString(); }
  public static string Cls(IntPtr h) { StringBuilder s = new StringBuilder(256); GetClassNameW(h, s, 256); return s.ToString(); }
  public static uint PidOf(IntPtr h) { uint p; GetWindowThreadProcessId(h, out p); return p; }
}
'@

function Show-Win([IntPtr]$h, [int]$depth) {
  $r = New-Object W32D+RECT
  [void][W32D]::GetWindowRect($h, [ref]$r)
  $id = [W32D]::GetDlgCtrlID($h)
  $probe = (' ' * $depth) + ('-' * [Math]::Max(0, $depth))
  Write-Output ('{0}[0x{1:X}] id={2} cls={3} vis={4} en={5} rect=({6},{7})-({8},{9}) text="{10}"' -f `
    $probe, $h.ToInt64(), $id, [W32D]::Cls($h), [W32D]::IsWindowVisible($h), [W32D]::IsWindowEnabled($h), `
    $r.L, $r.T, $r.R, $r.B, [W32D]::Txt($h))
}

$tops = [W32D]::Tops()
foreach ($h in $tops) {
  $p = [int][W32D]::PidOf($h)
  $t = [W32D]::Txt($h)
  $vis = [W32D]::IsWindowVisible($h)
  $pidOk = ($Pid_ -eq 0) -or ($p -eq $Pid_)
  $titleOk = ($TitleLike -eq '') -or ($t -like "*$TitleLike*")
  if (-not ($All -or ($pidOk -and $titleOk))) { continue }
  if (-not $IncludeInvisible -and -not $vis) { continue }
  Write-Output ''
  Write-Output ('=== TOP hwnd=0x{0:X} pid={1} cls={2} vis={3}' -f $h.ToInt64(), $p, [W32D]::Cls($h), $vis)
  Show-Win $h 0
  foreach ($c in [W32D]::Kids($h)) {
    if (-not $IncludeInvisible -and -not [W32D]::IsWindowVisible($c)) { continue }
    Show-Win $c 1
  }
}
