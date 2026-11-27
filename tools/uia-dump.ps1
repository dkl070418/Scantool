# uia-dump.ps1 - dump UI Automation tree of a window (ASCII only)
param(
  [string]$TitleLike = 'PaperStream',
  [int]$MaxDepth = 14
)
$ErrorActionPreference = 'SilentlyContinue'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::RootElement
$cond = New-Object System.Windows.Automation.PropertyCondition(
  [System.Windows.Automation.AutomationElement]::NameProperty, $TitleLike)
$wins = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
if ($wins.Count -eq 0) {
  # fall back: enumerate all children and match with -like
  $all = $root.FindAll([System.Windows.Automation.TreeScope]::Children,
    [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($w in $all) {
    $n = $w.Current.Name
    if ($n -and ($n -like "*$TitleLike*")) { $wins = @($w); break }
  }
}
if ($wins.Count -eq 0) { Write-Output "window not found: $TitleLike"; exit 1 }

$walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker

function Show-El($el, $depth) {
  if ($depth -gt $MaxDepth) { return }
  $c = $el.Current
  $extra = ''
  try {
    $p = $el.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    if ($p) { $extra += ' toggle=' + $p.Current.ToggleState }
  } catch { }
  try {
    $p2 = $el.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    if ($p2) { $extra += ' selected=' + $p2.Current.IsSelected }
  } catch { }
  try {
    $p3 = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
    if ($p3) { $extra += ' value="' + $p3.Current.Value + '"' }
  } catch { }
  $indent = ' ' * ($depth * 2)
  Write-Output ("{0}[{1}] id={2} name=""{3}""{4}" -f $indent, $c.ControlType.ProgrammaticName.Replace('ControlType.',''), $c.AutomationId, $c.Name, $extra)
  $kid = $walker.GetFirstChild($el)
  while ($kid -ne $null) {
    Show-El $kid ($depth + 1)
    $kid = $walker.GetNextSibling($kid)
  }
}

foreach ($w in $wins) {
  Write-Output '===== WINDOW ====='
  Show-El $w 0
}
