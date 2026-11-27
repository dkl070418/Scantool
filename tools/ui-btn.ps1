param([switch]$List, [int]$Index = -1, [string]$Exe = 'ScandTool')
$ErrorActionPreference = 'Continue'

Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public class Win2 {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr h);
  public static List<IntPtr> Buttons(IntPtr parent){
    var res = new List<IntPtr>();
    EnumChildWindows(parent, delegate(IntPtr h, IntPtr l){
      var cn = new StringBuilder(256);
      GetClassName(h, cn, 256);
      if (cn.ToString().ToUpper().Contains("BUTTON")) res.Add(h);
      return true;
    }, IntPtr.Zero);
    return res;
  }
  public static string Text(IntPtr h){
    var sb = new StringBuilder(256); GetWindowText(h, sb, 256); return sb.ToString();
  }
  public static void Click(IntPtr h){ SendMessage(h, 0x00F5, IntPtr.Zero, IntPtr.Zero); }
}
'@

$p = Get-Process $Exe -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "FAIL: process not running"; exit 1 }
$main = $p.MainWindowHandle
if ($main -eq [IntPtr]::Zero) { Write-Output "FAIL: no main window"; exit 1 }

$btns = [Win2]::Buttons($main)
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("main=" + $main + "  buttons=" + $btns.Count)
$i = 0
foreach ($b in $btns) {
    $lines.Add(("{0}  hwnd={1}  enabled={2}  text=[{3}]" -f $i, $b, [Win2]::IsWindowEnabled($b), [Win2]::Text($b)))
    $i++
}
$out = 'H:\Software\Scand\logs\buttons.txt'
[System.IO.File]::WriteAllLines($out, $lines, [System.Text.Encoding]::UTF8)
$lines | ForEach-Object { Write-Output $_ }

if (-not $List -and $Index -ge 0) {
    if ($Index -ge $btns.Count) { Write-Output "FAIL: index out of range"; exit 1 }
    Write-Output ("clicking index " + $Index + " ...")
    [Win2]::Click($btns[$Index])
    Start-Sleep -Milliseconds 4000
    Write-Output "clicked"
}
