# hotkey-capture-test.ps1 - regression test for the press-to-record hotkey boxes (ASCII only)
#   usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\hotkey-capture-test.ps1 -TargetPid <ScandTool pid>
#   It brings ScandTool to the front, clicks the scan-hotkey box and sends real keys, so do not run it
#   while you are typing in another window. The box is put back to its original text at the end.
param([Parameter(Mandatory=$true)][int]$TargetPid)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public class HK {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr p, EnumProc cb, IntPtr l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, StringBuilder l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, string l);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();

  public static string Text(IntPtr h) { var sb = new StringBuilder(512); SendMessage(h, 0x000D, (IntPtr)512, sb); return sb.ToString(); }
  public static void SetText(IntPtr h, string s) { SendMessage(h, 0x000C, IntPtr.Zero, s); }
  public static string Cls(IntPtr h) { var sb = new StringBuilder(256); GetClassNameW(h, sb, 256); return sb.ToString(); }
  public static List<IntPtr> Edits = new List<IntPtr>();
  public static void Collect(IntPtr parent) {
    Edits.Clear();
    EnumChildWindows(parent, delegate(IntPtr h, IntPtr l) {
      string c = Cls(h);
      if (c.IndexOf("EDIT", StringComparison.OrdinalIgnoreCase) >= 0 && IsWindowVisible(h)) Edits.Add(h);
      return true; }, IntPtr.Zero);
  }
  public static void Key(byte vk, bool down) { keybd_event(vk, 0, down ? 0u : 2u, UIntPtr.Zero); }
  public static void Tap(byte vk) { System.Threading.Thread.Sleep(60); Key(vk, true); System.Threading.Thread.Sleep(60); Key(vk, false); }
  public static void Click(IntPtr h) { PostMessage(h, 0x0201, (IntPtr)1, (IntPtr)0x00050005); PostMessage(h, 0x0202, IntPtr.Zero, (IntPtr)0x00050005); }
}
'@

$main = [IntPtr]::Zero
[HK]::EnumWindows({ param($h, $l)
  $owner = 0
  [void][HK]::GetWindowThreadProcessId($h, [ref]$owner)
  if ($owner -eq $TargetPid -and [HK]::IsWindowVisible($h)) {
    $sb = New-Object System.Text.StringBuilder 256
    [void][HK]::GetWindowTextW($h, $sb, 256)
    if ($sb.Length -gt 0) { $script:main = $h; return $false }
  }
  return $true }, [IntPtr]::Zero) | Out-Null
if ($script:main -eq [IntPtr]::Zero) { 'FAIL: main window not found'; exit 1 }

[void][HK]::ShowWindow($script:main, 9)
[void][HK]::SetForegroundWindow($script:main)
Start-Sleep -Milliseconds 500
if ([HK]::GetForegroundWindow() -ne $script:main) { 'ABORT: cannot foreground the app, no keys sent'; exit 2 }

[HK]::Collect($script:main)
$idx = -1
for ($i = 0; $i -lt [HK]::Edits.Count; $i++) { if ([HK]::Text([HK]::Edits[$i]) -eq 'PgUp') { $idx = $i } }
if ($idx -lt 1) { 'FAIL: cannot locate the hotkey boxes (PgUp box not found)'; exit 1 }
$target = [HK]::Edits[$idx - 1]
$initial = [HK]::Text($target)
"scan hotkey box initial value = [$initial]"

function Check($name, $expect) {
  $got = [HK]::Text($target)
  $ok = if ($got -eq $expect) { 'PASS' } else { 'FAIL' }
  "{0,-24} -> [{1}]  expect [{2}]  {3}" -f $name, $got, $expect, $ok
}

[HK]::Click($target); Start-Sleep -Milliseconds 300

[HK]::Key(0x11, $true); Start-Sleep -Milliseconds 90; [HK]::Tap(0x78); [HK]::Key(0x11, $false); Start-Sleep -Milliseconds 250
Check 'press Ctrl+F9' 'Ctrl+F9'
[HK]::Tap(0x1B); Start-Sleep -Milliseconds 250
Check 'Esc (revert)' $initial

[HK]::Tap(0x7B); Start-Sleep -Milliseconds 250
Check 'press F12' 'F12'
[HK]::Tap(0x1B); Start-Sleep -Milliseconds 250
Check 'Esc (revert)' $initial

[HK]::Tap(0x22); Start-Sleep -Milliseconds 250
Check 'press PgDn (was a global hotkey)' 'PgDn'
[HK]::Tap(0x1B); Start-Sleep -Milliseconds 250
Check 'Esc (revert)' $initial

[HK]::Key(0x12, $true); [HK]::Key(0x10, $true); Start-Sleep -Milliseconds 120; [HK]::Tap(0x50)
[HK]::Key(0x10, $false); [HK]::Key(0x12, $false); Start-Sleep -Milliseconds 300
Check 'press Alt+Shift+P (mnemonic P)' 'Alt+Shift+P'
[HK]::Tap(0x7A); Start-Sleep -Milliseconds 250
Check 'press F11 right after' 'F11'
[HK]::Tap(0x1B); Start-Sleep -Milliseconds 250
Check 'Esc (revert)' $initial

[HK]::Key(0x11, $true); [HK]::Key(0x10, $true); Start-Sleep -Milliseconds 120; [HK]::Tap(0x31)
[HK]::Key(0x10, $false); [HK]::Key(0x11, $false); Start-Sleep -Milliseconds 300
Check 'press Ctrl+Shift+1' 'Ctrl+Shift+1'

[HK]::SetText($target, $initial); Start-Sleep -Milliseconds 200
"restored -> [" + [HK]::Text($target) + "]"
