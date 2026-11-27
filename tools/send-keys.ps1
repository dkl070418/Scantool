# send-keys.ps1 - send a key combination to the system (works with RegisterHotKey targets)
#   -Keys "Ctrl+F1" / "Alt+F1" / "PgUp" / "PgDn" / "Pause" / "Alt+M"
param([Parameter(Mandatory=$true)][string]$Keys, [int]$DelayMs = 120)
$ErrorActionPreference = 'Stop'

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class SendKey {
  [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  const uint KEYUP = 0x0002;

  public static byte Vk(string name) {
    switch (name.ToLowerInvariant()) {
      case "ctrl": case "control": return 0x11;
      case "alt": return 0x12;
      case "shift": return 0x10;
      case "win": return 0x5B;
      case "pgup": case "pageup": return 0x21;
      case "pgdn": case "pagedown": return 0x22;
      case "pause": case "break": return 0x13;
      case "esc": return 0x1B;
      default:
        if (name.Length == 1 && char.IsLetter(name[0])) return (byte)(0x41 + (name.ToUpperInvariant()[0] - 'A'));
        if (name.Length == 1 && char.IsDigit(name[0])) return (byte)(0x30 + (name[0] - '0'));
        if (name[0] == 'F' || name[0] == 'f') return (byte)(0x70 + int.Parse(name.Substring(1)) - 1);
        throw new Exception("unknown key: " + name);
    }
  }
  public static void Send(string combo) {
    string[] parts = combo.Split('+');
    byte[] mods = new byte[parts.Length - 1];
    for (int i = 0; i < parts.Length - 1; i++) mods[i] = Vk(parts[i].Trim());
    byte key = Vk(parts[parts.Length - 1].Trim());
    foreach (var m in mods) { keybd_event(m, 0, 0, UIntPtr.Zero); System.Threading.Thread.Sleep(30); }
    keybd_event(key, 0, 0, UIntPtr.Zero);
    System.Threading.Thread.Sleep(60);
    keybd_event(key, 0, KEYUP, UIntPtr.Zero);
    for (int i = mods.Length - 1; i >= 0; i--) { System.Threading.Thread.Sleep(30); keybd_event(mods[i], 0, KEYUP, UIntPtr.Zero); }
  }
}
'@
[SendKey]::Send($Keys)
Start-Sleep -Milliseconds $DelayMs
Write-Output ("sent: " + $Keys)
