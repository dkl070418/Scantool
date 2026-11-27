# probe-slot-consistency.ps1 - isolate whether editing SettingInfo.ini or deleting slot files breaks the driver
$ErrorActionPreference = 'Stop'
$fts = 'C:\ProgramData\Fujitsu\iCube\FTS'
$ini = Join-Path $fts 'SettingInfo.ini'
$enc = [System.Text.Encoding]::GetEncoding(936)
$log = 'H:\Software\Scand\logs\tool.log'

Add-Type -TypeDefinition @'
using System; using System.Text; using System.Runtime.InteropServices;
public class PZ {
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  public static IntPtr Find() {
    IntPtr f = IntPtr.Zero;
    EnumWindows(delegate(IntPtr h, IntPtr l) {
      StringBuilder t = new StringBuilder(512); GetWindowTextW(h, t, 512);
      if (t.ToString().StartsWith("PaperStream IP (TWAIN)")) { f = h; return false; }
      return true; }, IntPtr.Zero);
    return f;
  }
}
'@
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public class PZ2 {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x,int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f,uint dx,uint dy,uint d,UIntPtr e);
  public static void Click(int x,int y){
    SetCursorPos(x,y); System.Threading.Thread.Sleep(160);
    mouse_event(0x0002,0,0,0,UIntPtr.Zero); System.Threading.Thread.Sleep(90);
    mouse_event(0x0004,0,0,0,UIntPtr.Zero); }
}
'@

function LogTail([int]$n) {
  (Get-Content $log -Tail $n -Encoding UTF8) | ForEach-Object { Write-Output ('    ' + $_) }
}

# 打开驱动界面并返回是否成功（成功后取消）
function Try-Open {
  $before = (Get-Content $log -Encoding UTF8 | Measure-Object).Count
  $proc = Get-Process ScandTool | Select-Object -First 1
  Add-Type -Name U -Namespace '' -MemberDefinition @'
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr FindWindowW(string c, string t);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
public delegate bool EnumProc(IntPtr h, IntPtr l);
public static IntPtr FindBtn(IntPtr root, string txt) {
  IntPtr res = IntPtr.Zero;
  EnumChildWindows(root, delegate(IntPtr h, IntPtr l) {
    var c = new System.Text.StringBuilder(256); GetClassNameW(h, c, 256);
    var t = new System.Text.StringBuilder(512); GetWindowTextW(h, t, 512);
    if (c.ToString().Contains("BUTTON") && t.ToString().Contains(txt)) { res = h; return false; }
    return true; }, IntPtr.Zero);
  return res;
}
'@ -ErrorAction SilentlyContinue
  $btn = [U]::FindBtn([IntPtr]$proc.MainWindowHandle, 'PaperStream')
  [void][U]::PostMessage($btn, 0x00F5, [IntPtr]::Zero, [IntPtr]::Zero)
  Start-Sleep -Seconds 13
  $h = [PZ]::Find()
  $ok = ($h -ne [IntPtr]::Zero)
  if ($ok) {
    # cancel
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $all = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    $w = $null
    foreach ($x in $all) { if ($x.Current.Name -like '*PaperStream IP (TWAIN)*') { $w = $x; break } }
    $d = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($e in $d) {
      if ($e.Current.Name -and $e.Current.Name.Contains('Bottom_Cancel')) {
        $r = $e.Current.BoundingRectangle
        if ($r.Width -gt 0) { [PZ2]::Click([int]($r.X + $r.Width / 2), [int]($r.Y + $r.Height / 2)); break }
      }
    }
    Start-Sleep -Seconds 7
  }
  return $ok
}

# ---- T1: 只改 ini 里一个槽的名字 ----
Copy-Item $ini "$ini.t1bak" -Force
$lines = Get-Content $ini -Encoding Default
$lines2 = $lines | ForEach-Object { if ($_ -match '^000012=') { '000012=临时-SLOTEST' } else { $_ } }
[System.IO.File]::WriteAllLines($ini, $lines2, $enc)
Write-Output 'T1: 仅把 000012 改名（不动文件）'
$ok1 = Try-Open
Write-Output ('    -> 驱动界面: ' + $(if ($ok1) { '正常打开' } else { '打不开(1105)' }))
Copy-Item "$ini.t1bak" $ini -Force

# ---- T2: 只删一个槽文件（000012），ini 不改 ----
$f12 = Join-Path $fts 'FTS_EX000012.xml'
$tmp = 'H:\Software\Scand\backup\_probe_FTS_EX000012.xml'
if (Test-Path $f12) { Move-Item $f12 $tmp -Force; Write-Output 'T2: 仅删除 FTS_EX000012.xml（ini 仍写着它）' }
$ok2 = Try-Open
Write-Output ('    -> 驱动界面: ' + $(if ($ok2) { '正常打开' } else { '打不开(1105)' }))
if (Test-Path $tmp) { Move-Item $tmp $f12 -Force; Write-Output '    已还原 FTS_EX000012.xml' }

Write-Output ''
Write-Output '当前 SettingInfo.ini 前 8 行:'
(Get-Content $ini -Encoding Default) | Select-Object -First 8 | ForEach-Object { Write-Output ('    ' + $_) }
