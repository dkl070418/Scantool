# uia-act.ps1 - act on UI Automation elements of the driver dialog (ASCII only)
param(
  [string]$WindowLike = 'PaperStream',
  [string]$SelectName = '',     # element Name suffix to Select()  (radio / list item)
  [string]$ClickName = '',      # element Name suffix to Invoke()
  [switch]$Dump
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::RootElement
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Children,
  [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $all) {
  $n = $w.Current.Name
  if ($n -and ($n -like "*$WindowLike*")) { $win = $w; break }
}
if (-not $win) { throw "window not found: $WindowLike" }

$desc = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants,
  [System.Windows.Automation.Condition]::TrueCondition)
Write-Output ("descendants: {0}" -f $desc.Count)

function Find-BySuffix($suffix) {
  foreach ($e in $desc) {
    $n = $e.Current.Name
    if ($n -and $n.Contains($suffix)) { return $e }
  }
  return $null
}

if ($SelectName -ne '') {
  $e = Find-BySuffix $SelectName
  if (-not $e) { throw "element not found: $SelectName" }
  $p = $e.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
  if (-not $p) { throw "no SelectionItemPattern: $SelectName" }
  $p.Select()
  Write-Output ("selected: {0}" -f $e.Current.Name)
  Start-Sleep -Milliseconds 400
}

if ($ClickName -ne '') {
  $e = Find-BySuffix $ClickName
  if (-not $e) { throw "element not found: $ClickName" }
  $p = $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
  if (-not $p) { throw "no InvokePattern: $ClickName" }
  $p.Invoke()
  Write-Output ("invoked: {0}" -f $e.Current.Name)
}
