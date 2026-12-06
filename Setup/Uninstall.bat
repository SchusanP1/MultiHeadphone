<# :
@echo off
set "_MH_SELF=%~f0"
start "" /b powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -STA -Command "Invoke-Expression ([System.IO.File]::ReadAllText($env:_MH_SELF))"
exit /b
#>

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

$SetupDir        = if ($env:_MH_SELF) { Split-Path -Parent $env:_MH_SELF } else { (Get-Location).Path }
$RootDir         = Split-Path -Parent $SetupDir
$BundledVbZip    = Join-Path $RootDir 'Drivers\VBCABLE_Driver_Pack46.zip'
$InstallDir      = Join-Path $env:LOCALAPPDATA 'Programs\MultiHeadphone'
$AppExe          = Join-Path $InstallDir 'MultiHeadphone.exe'
$OldInstallDir   = Join-Path $env:LOCALAPPDATA 'Programs\DoubleHeadphones'
$ProgramsDir     = [Environment]::GetFolderPath('Programs')
$StartLnk        = Join-Path $ProgramsDir 'MultiHeadphone.lnk'
$OldStartLnk     = Join-Path $ProgramsDir 'Double Headphones.lnk'
$OldStartDir     = Join-Path $ProgramsDir 'Double Headphones'
$DesktopDir      = [Environment]::GetFolderPath('Desktop')
$DesktopLnk      = Join-Path $DesktopDir 'MultiHeadphone.lnk'
$OldDesktopLnk   = Join-Path $DesktopDir 'Double Headphones.lnk'
$RunKey          = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$RunName         = 'MultiHeadphone'
$UninstallKey    = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MultiHeadphone'
$OldUninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\DoubleHeadphones'
$DriverWorkDir   = Join-Path $env:TEMP 'MultiHeadphoneDrivers'

function Is-MultiInstalled { return (Test-Path $AppExe) }

function Is-DoubleInstalled {
    return (Test-Path $OldInstallDir) -or (Test-Path $OldStartLnk) -or (Test-Path $OldDesktopLnk) -or (Test-Path $OldUninstallKey)
}

function Is-VbCableInstalled {
    foreach ($k in Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render' -ErrorAction SilentlyContinue) {
        $s = (Get-ItemProperty $k.PSPath -ErrorAction SilentlyContinue).DeviceState
        $p = Get-ItemProperty (Join-Path $k.PSPath 'Properties') -ErrorAction SilentlyContinue
        if ($s -eq 1 -and $p.'{b3f8fa53-0004-438e-9003-51a46e139bfc},6' -like '*VB-Audio Virtual Cable*') { return $true }
    }
    return $false
}

function Find-VbSetupExe {
    $candidates = @(
        (Join-Path $DriverWorkDir 'vbcable\VBCABLE_Setup_x64.exe'),
        (Join-Path $env:TEMP 'DoubleHeadphonesDrivers\vbcable\VBCABLE_Setup_x64.exe')
    )
    foreach ($c in $candidates) { if (Test-Path $c) { return $c } }
    return $null
}

$form = New-Object System.Windows.Forms.Form
$form.Text = 'MultiHeadphone Setup - Uninstall'
$form.Size = New-Object System.Drawing.Size(460, 325)
$form.StartPosition = 'CenterScreen'
$form.FormBorderStyle = 'FixedDialog'
$form.MaximizeBox = $false
$form.Font = New-Object System.Drawing.Font('Segoe UI', 9.25)

$titleLbl = New-Object System.Windows.Forms.Label
$titleLbl.Text = 'Uninstall MultiHeadphone'
$titleLbl.Font = New-Object System.Drawing.Font('Segoe UI', 13, [System.Drawing.FontStyle]::Bold)
$titleLbl.Location = New-Object System.Drawing.Point(20, 16)
$titleLbl.Size = New-Object System.Drawing.Size(410, 26)
$form.Controls.Add($titleLbl)

$statusLbl = New-Object System.Windows.Forms.Label
$statusLbl.Text = 'Choose what you want to remove:'
$statusLbl.Location = New-Object System.Drawing.Point(22, 46)
$statusLbl.Size = New-Object System.Drawing.Size(410, 20)
$statusLbl.ForeColor = [System.Drawing.Color]::FromArgb(80, 80, 80)
$form.Controls.Add($statusLbl)

$chkUnMulti = New-Object System.Windows.Forms.CheckBox
$chkUnMulti.Location = New-Object System.Drawing.Point(22, 80)
$chkUnMulti.Size = New-Object System.Drawing.Size(415, 24)
$form.Controls.Add($chkUnMulti)

$chkUnDouble = New-Object System.Windows.Forms.CheckBox
$chkUnDouble.Location = New-Object System.Drawing.Point(22, 108)
$chkUnDouble.Size = New-Object System.Drawing.Size(415, 24)
$form.Controls.Add($chkUnDouble)

$chkUnVb = New-Object System.Windows.Forms.CheckBox
$chkUnVb.Location = New-Object System.Drawing.Point(22, 136)
$chkUnVb.Size = New-Object System.Drawing.Size(415, 24)
$form.Controls.Add($chkUnVb)

$progress = New-Object System.Windows.Forms.ProgressBar
$progress.Location = New-Object System.Drawing.Point(22, 176)
$progress.Size = New-Object System.Drawing.Size(400, 20)
$progress.Minimum = 0
$progress.Maximum = 100
$progress.Value = 0
$form.Controls.Add($progress)

$stepLbl = New-Object System.Windows.Forms.Label
$stepLbl.Text = 'Ready.'
$stepLbl.Location = New-Object System.Drawing.Point(22, 202)
$stepLbl.Size = New-Object System.Drawing.Size(400, 20)
$stepLbl.ForeColor = [System.Drawing.Color]::FromArgb(80, 80, 80)
$form.Controls.Add($stepLbl)

$btnUninstall = New-Object System.Windows.Forms.Button
$btnUninstall.Text = 'Uninstall'
$btnUninstall.Location = New-Object System.Drawing.Point(212, 236)
$btnUninstall.Size = New-Object System.Drawing.Size(120, 32)
$btnUninstall.Font = New-Object System.Drawing.Font('Segoe UI', 9.25, [System.Drawing.FontStyle]::Bold)
$form.Controls.Add($btnUninstall)

$btnClose = New-Object System.Windows.Forms.Button
$btnClose.Text = 'Close'
$btnClose.Location = New-Object System.Drawing.Point(340, 236)
$btnClose.Size = New-Object System.Drawing.Size(82, 32)
$btnClose.Add_Click({ $form.Close() })
$form.Controls.Add($btnClose)

function Set-Step([int]$pct, [string]$msg) {
    $progress.Value = [Math]::Min(100, [Math]::Max(0, $pct))
    $stepLbl.Text = $msg
    [System.Windows.Forms.Application]::DoEvents()
}

function Refresh-State {
    $m = Is-MultiInstalled
    $d = Is-DoubleInstalled
    $vb = Is-VbCableInstalled

    $chkUnMulti.Text  = if ($m)  { 'Uninstall MultiHeadphone (installed)' } else { 'Uninstall MultiHeadphone (not installed)' }
    $chkUnMulti.Checked = $m
    $chkUnDouble.Text = if ($d)  { 'Also uninstall Double Headphones (installed)' } else { 'Also uninstall Double Headphones (not installed)' }
    $chkUnDouble.Checked = $d
    $chkUnVb.Text     = if ($vb) { 'Also uninstall VB-Audio Virtual Cable driver (installed)' } else { 'Also uninstall VB-Audio Virtual Cable driver (not installed)' }
    $chkUnVb.Checked  = $vb
    $btnUninstall.Enabled = ($m -or $d -or $vb)
}

$btnUninstall.Add_Click({
    if (-not ($chkUnMulti.Checked -or $chkUnDouble.Checked -or $chkUnVb.Checked)) {
        [System.Windows.Forms.MessageBox]::Show($form, 'Please tick at least one item to uninstall.',
            'Uninstall', [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Information) | Out-Null
        return
    }

    $btnUninstall.Enabled = $false
    $btnClose.Enabled = $false
    $vbRemovedPrompt = $false
    try {
        if ($chkUnMulti.Checked) {
            Set-Step 25 'Removing MultiHeadphone...'
            Get-Process -Name MultiHeadphone -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 350
            Remove-ItemProperty -Path $RunKey -Name $RunName -ErrorAction SilentlyContinue
            Remove-Item $StartLnk -Force -ErrorAction SilentlyContinue
            Remove-Item $DesktopLnk -Force -ErrorAction SilentlyContinue
            Remove-Item $UninstallKey -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item $InstallDir -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item (Join-Path $env:APPDATA 'MultiHeadphone') -Recurse -Force -ErrorAction SilentlyContinue
        }

        if ($chkUnDouble.Checked) {
            Set-Step 55 'Removing Double Headphones...'
            Get-Process -Name DoubleHeadphones,DoubleHeadphonesSettings -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 350
            Remove-ItemProperty -Path $RunKey -Name 'DoubleHeadphones' -ErrorAction SilentlyContinue
            Remove-Item $OldStartLnk -Force -ErrorAction SilentlyContinue
            Remove-Item $OldStartDir -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item $OldDesktopLnk -Force -ErrorAction SilentlyContinue
            Remove-Item $OldUninstallKey -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item $OldInstallDir -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item (Join-Path $env:APPDATA 'DoubleHeadphones Companion') -Recurse -Force -ErrorAction SilentlyContinue
            schtasks /Delete /TN 'DoubleHeadphones-NameVirtualOutput' /F 2>$null | Out-Null
        }

        if ($chkUnVb.Checked) {
            Set-Step 80 'Launching VB-Audio Virtual Cable uninstaller...'
            $vbExe = Find-VbSetupExe
            if (-not $vbExe -and (Test-Path $BundledVbZip)) {
                $dir = Join-Path $DriverWorkDir 'vbcable'
                New-Item -ItemType Directory -Force -Path $dir | Out-Null
                Expand-Archive -Path $BundledVbZip -DestinationPath $dir -Force
                $vbExe = Join-Path $dir 'VBCABLE_Setup_x64.exe'
            }
            if ($vbExe) {
                $vbRemovedPrompt = $true
                Start-Process -FilePath $vbExe -WorkingDirectory (Split-Path $vbExe -Parent) -Verb RunAs -Wait
            } else {
                $vbRemovedPrompt = $true
                Start-Process powershell.exe -Verb RunAs -Wait -ArgumentList @(
                    '-NoProfile', '-Command',
                    '$out = pnputil /enum-drivers | Out-String; foreach ($block in ($out -split "`r?`n`r?`n")) { if ($block -match "VB-Audio|vbaudio") { if ($block -match "Published Name\s*:\s*(\S+)") { pnputil /delete-driver $Matches[1] /uninstall /force } } }'
                )
            }
            Remove-Item $DriverWorkDir -Recurse -Force -ErrorAction SilentlyContinue
            Remove-Item (Join-Path $env:TEMP 'DoubleHeadphonesDrivers') -Recurse -Force -ErrorAction SilentlyContinue
        }

        Set-Step 100 'Uninstall complete.'
        Refresh-State
        $btnClose.Enabled = $true
        $msg = 'Selected items have been removed.'
        if ($vbRemovedPrompt) { $msg += "`n`nRestart your PC once to finish removing the VB-Audio Virtual Cable driver." }
        [System.Windows.Forms.MessageBox]::Show($form, $msg, 'MultiHeadphone Uninstall',
            [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Information) | Out-Null
    } catch {
        Set-Step 0 ("Error: " + $_.Exception.Message)
        Refresh-State
        $btnClose.Enabled = $true
        [System.Windows.Forms.MessageBox]::Show($form, $_.Exception.Message, 'Uninstall Error',
            [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
    }
})

Refresh-State
[void]$form.ShowDialog()
