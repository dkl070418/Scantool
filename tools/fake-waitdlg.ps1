# fake-waitdlg.ps1 - stand-in for the driver's "continue scanning" dialog (test the auto-finish watcher)
param([int]$Seconds = 30, [string]$ButtonText = '')
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

if ([string]::IsNullOrEmpty($ButtonText)) { $ButtonText = [string][char]0x5B8C + [string][char]0x6210 }   # 0x5B8C 0x6210 = wan cheng
$marker = 'H:\Software\Scand\logs\_fake-clicked.txt'
if (Test-Path $marker) { Remove-Item $marker -Force }

$f = New-Object System.Windows.Forms.Form
$f.Text = 'PaperStream IP'          # same title as the real driver dialog
$f.ClientSize = New-Object System.Drawing.Size 460, 180
$f.StartPosition = 'CenterScreen'
$f.TopMost = $true
$lbl = New-Object System.Windows.Forms.Label
$lbl.Text = "FAKE wait dialog (button shown below)"
$lbl.SetBounds(20, 20, 420, 60)
$f.Controls.Add($lbl)
$btn = New-Object System.Windows.Forms.Button
$btn.Text = $ButtonText
$btn.SetBounds(330, 120, 110, 30)
$btn.Add_Click({
    "clicked at $(Get-Date -Format 'HH:mm:ss')" | Set-Content -LiteralPath $marker -Encoding UTF8
    $f.Close()
})
$f.Controls.Add($btn)

$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = ($Seconds * 1000)
$timer.Add_Tick({ $timer.Stop(); $f.Close() })
$timer.Start()
Write-Output "fake dialog shown (title='PaperStream IP', button='$ButtonText'), auto-close in $Seconds s"
[void]$f.ShowDialog()
Write-Output ("clicked marker exists: {0}" -f (Test-Path $marker))
