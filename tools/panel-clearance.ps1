# panel-clearance.ps1 - report clearance between each control and its parent group box
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::RootElement
$all = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$w = $null
foreach ($x in $all) { if ($x.Current.Name -like '*Scan*' -or $x.Current.Name -like '*fi-7460*') { $w = $x; break } }
if (-not $w) { throw 'main window not found' }

$walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
$rows = @()

function Walk($el, $parentName) {
  $k = $walker.GetFirstChild($el)
  while ($k -ne $null) {
    $ct = $k.Current.ControlType.ProgrammaticName.Replace('ControlType.', '')
    $nm = $k.Current.Name
    $ce = $k.Current.BoundingRectangle
    $pe = $el.Current.BoundingRectangle
    if ($ct -eq 'Group' -or $ct -eq 'Pane') {
      # descend with new parent name
      $pn = if ($nm) { $nm } else { $parentName }
      Walk $k $pn
    } else {
      if ($ce.Width -gt 0) {
        $rightGap = [int]($pe.Right - $ce.Right)
        $bottomGap = [int]($pe.Bottom - $ce.Bottom)
        if ($rightGap -lt 12 -or $bottomGap -lt 4) {
          $script:rows += [pscustomobject]@{
            Group = $parentName; Type = $ct; Text = $nm
            RightGap = $rightGap; BottomGap = $bottomGap
            Left = [int]$ce.Left; Right = [int]$ce.Right
          }
        }
      }
    }
    $k = $walker.GetNextSibling($k)
  }
}

Walk $w '(form)'
if ($rows.Count -eq 0) { Write-Output 'all controls have >=12px right clearance' }
else {
  $rows | Sort-Object RightGap | Format-Table -AutoSize Group, Type, Text, RightGap, BottomGap | Out-String -Width 130 | Write-Output
}
