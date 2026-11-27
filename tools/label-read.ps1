# label-read.ps1 - read the mandatory integrity label of files/folders (ASCII only)
param([Parameter(Mandatory=$true)][string[]]$Paths)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public class LBL {
  [StructLayout(LayoutKind.Sequential)] struct LUID { public uint Low; public int High; }
  [StructLayout(LayoutKind.Sequential)] struct LUID_AND_ATTRIBUTES { public LUID Luid; public uint Attributes; }
  [StructLayout(LayoutKind.Sequential)] struct TOKEN_PRIVILEGES { public uint Count; public LUID_AND_ATTRIBUTES P; }
  [StructLayout(LayoutKind.Sequential)] struct ACE_HEADER { public byte AceType; public byte AceFlags; public ushort AceSize; }
  [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
  [DllImport("advapi32.dll", SetLastError=true)] static extern bool OpenProcessToken(IntPtr p, uint acc, out IntPtr tok);
  [DllImport("advapi32.dll", SetLastError=true, CharSet=CharSet.Unicode)] static extern bool LookupPrivilegeValue(string s, string n, out LUID luid);
  [DllImport("advapi32.dll", SetLastError=true)] static extern bool AdjustTokenPrivileges(IntPtr tok, bool disable, ref TOKEN_PRIVILEGES np, uint len, IntPtr prev, IntPtr ret);
  [DllImport("advapi32.dll", SetLastError=true, CharSet=CharSet.Unicode)]
  static extern uint GetNamedSecurityInfo(string name, int type, uint info, IntPtr owner, IntPtr group, IntPtr dacl, out IntPtr sacl, out IntPtr sd);
  [DllImport("advapi32.dll")] static extern IntPtr GetAce(IntPtr acl, uint index, out IntPtr ace);
  [DllImport("advapi32.dll")] static extern ushort GetAclInformation(IntPtr acl, IntPtr info, uint len, int cls);
  [DllImport("advapi32.dll", CharSet=CharSet.Unicode)] static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr str);
  [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);
  [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthority(IntPtr sid, int idx);
  [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
  const int SE_FILE_OBJECT = 1, SACL_SECURITY_INFORMATION = 0x10, ACL_SIZE_INFORMATION = 2, SYSTEM_MANDATORY_LABEL_ACE = 0x11;

  public static string Read(string path) {
    IntPtr tok;
    if (OpenProcessToken(GetCurrentProcess(), 0x28, out tok)) {
      var tp = new TOKEN_PRIVILEGES();
      LUID luid;
      if (LookupPrivilegeValue(null, "SeSecurityPrivilege", out luid)) {
        tp.Count = 1; tp.P = new LUID_AND_ATTRIBUTES(); tp.P.Luid = luid; tp.P.Attributes = 2;
        AdjustTokenPrivileges(tok, false, ref tp, (uint)Marshal.SizeOf(typeof(TOKEN_PRIVILEGES)), IntPtr.Zero, IntPtr.Zero);
      }
    }
    IntPtr sacl, sd;
    uint rc = GetNamedSecurityInfo(path, SE_FILE_OBJECT, SACL_SECURITY_INFORMATION, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out sacl, out sd);
    if (rc != 0) return "GetNamedSecurityInfo err " + rc;
    if (sacl == IntPtr.Zero) return "no SACL";
    IntPtr info = Marshal.AllocHGlobal(16);
    if (GetAclInformation(sacl, info, 12, ACL_SIZE_INFORMATION) == 0) { Marshal.FreeHGlobal(info); return "GetAclInformation failed"; }
    int aceCount = Marshal.ReadInt32(info);
    Marshal.FreeHGlobal(info);
    var sb = new StringBuilder();
    for (int i = 0; i < aceCount; i++) {
      IntPtr ace; if (GetAce(sacl, (uint)i, out ace) == IntPtr.Zero) continue;
      var h = (ACE_HEADER)Marshal.PtrToStructure(ace, typeof(ACE_HEADER));
      if (h.AceType != SYSTEM_MANDATORY_LABEL_ACE) continue;
      IntPtr sid = new IntPtr(ace.ToInt64() + 8);    // after header + DWORD mask
      IntPtr ps; string s = "?";
      if (ConvertSidToStringSid(sid, out ps)) { s = Marshal.PtrToStringUni(ps); LocalFree(ps); }
      int cnt = Marshal.ReadByte(GetSidSubAuthorityCount(sid), 0);
      int lvl = Marshal.ReadInt32(GetSidSubAuthority(sid, cnt - 1), 0);
      sb.Append("label=" + s + " level=0x" + lvl.ToString("X4"));
      sb.Append(lvl <= 0x1000 ? " (Low)" : lvl <= 0x2000 ? " (Medium)" : lvl <= 0x3000 ? " (High)" : " (System)");
    }
    return sb.Length == 0 ? "no integrity label ACE" : sb.ToString();
  }
}
'@
foreach ($p in $Paths) {
  try { "$p`n    -> " + [LBL]::Read($p) } catch { "$p`n    -> ERROR " + $_.Exception.Message }
}
