# api-only-test.ps1 - can PFU.ScandAllPRO.dll be loaded WITHOUT a ScandAll PRO installation?
# Must run under 32-bit PowerShell (SysWOW64). ASCII only.
param([Parameter(Mandatory=$true)][string]$ApiDir)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public class K32 {
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetDllDirectory(string p);
  [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] public static extern bool SetCurrentDirectory(string p);
}
'@
"64bitProcess = " + [Environment]::Is64BitProcess
"api dir       = $ApiDir"
"SetDllDirectory = " + [K32]::SetDllDirectory($ApiDir)
"SetCurrentDirectory = " + [K32]::SetCurrentDirectory($ApiDir)
try {
  $asm = [Reflection.Assembly]::LoadFrom((Join-Path $ApiDir 'PFU.ScandAllPRO.dll'))
  "Assembly loaded: " + $asm.FullName
  $bp = $asm.GetType('PFU.ScandAllPRO.BatchProfile')
  "type BatchProfile = " + $bp
  $null = $bp.GetMethod('Init', [Type]::EmptyTypes).Invoke($null, $null)
  "Init OK, version = " + $bp.GetMethod('GetVersion', [Type]::EmptyTypes).Invoke($null, $null)
  $obj = [Activator]::CreateInstance($bp)
  $profiles = $bp.GetMethod('GetList').Invoke($obj, @([int16]0))
  "GetList(public) = " + ($profiles -join ', ')
} catch {
  $e = $_.Exception
  while ($e.InnerException) { $e = $e.InnerException }
  "FAILED: " + $e.GetType().FullName + " : " + $e.Message
}
