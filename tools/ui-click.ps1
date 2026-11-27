param([string]$Id = 'btnScan', [int]$WaitMs = 6000, [string]$Exe = 'ScandTool')
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$p = Get-Process $Exe -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $p) { Write-Output "FAIL: process not running"; exit 1 }

$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $p.Id)
$win = $null
for ($i = 0; $i -lt 10; $i++) {
    $win = $root.FindFirst([System.Windows.Automation.TreeScope]::Children, $cond)
    if ($win) { break }
    Start-Sleep -Milliseconds 500
}
if (-not $win) { Write-Output "FAIL: window not found"; exit 1 }
Write-Output ("window ok  pid=" + $p.Id)

$bcond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $Id)
$btn = $win.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $bcond)
if (-not $btn) {
    Write-Output ("FAIL: id [" + $Id + "] not found. available ids:")
    $all = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($e in $all) { try { if ($e.Current.AutomationId) { Write-Output ("   " + $e.Current.AutomationId) } } catch {} }
    exit 1
}
Write-Output ("found id=" + $btn.Current.AutomationId + "  enabled=" + $btn.Current.IsEnabled)
try {
    $pat = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $pat.Invoke()
    Write-Output "invoked, waiting ..."
} catch {
    Write-Output ("invoke failed: " + $_.Exception.Message)
    exit 1
}
Start-Sleep -Milliseconds $WaitMs
Write-Output "done"
