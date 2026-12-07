<# :
@echo off
set "_MH_SELF=%~f0"
start "" /b powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -STA -Command "Invoke-Expression ([System.IO.File]::ReadAllText($env:_MH_SELF))"
exit /b
#>

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$SetupDir        = if ($env:_MH_SELF) { Split-Path -Parent $env:_MH_SELF } else { (Get-Location).Path }
$RootDir         = Split-Path -Parent $SetupDir
$SourceExe       = Join-Path $RootDir 'MultiHeadphone.exe'
$BundledVbZip    = Join-Path $RootDir 'Drivers\VBCABLE_Driver_Pack46.zip'
$UninstallBat    = Join-Path $SetupDir 'Uninstall.bat'
$InstallDir      = Join-Path $env:LOCALAPPDATA 'Programs\MultiHeadphone'
$AppExe          = Join-Path $InstallDir 'MultiHeadphone.exe'
$ProgramsDir     = [Environment]::GetFolderPath('Programs')
$StartLnk        = Join-Path $ProgramsDir 'MultiHeadphone.lnk'
$DesktopDir      = [Environment]::GetFolderPath('Desktop')
$DesktopLnk      = Join-Path $DesktopDir 'MultiHeadphone.lnk'
$RunKey          = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$RunName         = 'MultiHeadphone'
$UninstallKey    = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MultiHeadphone'
$DriverWorkDir   = Join-Path $env:TEMP 'MultiHeadphoneDrivers'

function Is-MultiInstalled { return (Test-Path $AppExe) }

function Is-VbCableInstalled {
    foreach ($k in Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render' -ErrorAction SilentlyContinue) {
        $s = (Get-ItemProperty $k.PSPath -ErrorAction SilentlyContinue).DeviceState
        $p = Get-ItemProperty (Join-Path $k.PSPath 'Properties') -ErrorAction SilentlyContinue
        if ($s -eq 1 -and ($p.'{b3f8fa53-0004-438e-9003-51a46e139bfc},6' -like '*VB-Audio Virtual Cable*' -or $p.'{a45c254e-df1c-438e-9003-51a46e139bfc},2' -like '*MultiHeadphone*')) { return $true }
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

function Is-StartupEnabled {
    try {
        $val = (Get-ItemProperty -Path $RunKey -Name $RunName -ErrorAction SilentlyContinue).$RunName
        return [bool]$val
    } catch { return $false }
}

$form = New-Object System.Windows.Forms.Form
$form.Text = 'MultiHeadphone Setup - Install'
$form.Size = New-Object System.Drawing.Size(460, 325)
$form.StartPosition = 'CenterScreen'
$form.FormBorderStyle = 'FixedDialog'
$form.MaximizeBox = $false
$form.Font = New-Object System.Drawing.Font('Segoe UI', 9.25)

$titleLbl = New-Object System.Windows.Forms.Label
$titleLbl.Text = 'Install MultiHeadphone'
$titleLbl.Font = New-Object System.Drawing.Font('Segoe UI', 13, [System.Drawing.FontStyle]::Bold)
$titleLbl.Location = New-Object System.Drawing.Point(20, 16)
$titleLbl.Size = New-Object System.Drawing.Size(410, 26)
$form.Controls.Add($titleLbl)

$statusLbl = New-Object System.Windows.Forms.Label
$statusLbl.Location = New-Object System.Drawing.Point(22, 46)
$statusLbl.Size = New-Object System.Drawing.Size(410, 20)
$statusLbl.ForeColor = [System.Drawing.Color]::FromArgb(80, 80, 80)
$form.Controls.Add($statusLbl)

$chkDesktop = New-Object System.Windows.Forms.CheckBox
$chkDesktop.Text = 'Create Desktop shortcut'
$chkDesktop.Checked = $true
$chkDesktop.Location = New-Object System.Drawing.Point(22, 80)
$chkDesktop.Size = New-Object System.Drawing.Size(410, 24)
$form.Controls.Add($chkDesktop)

$chkStartup = New-Object System.Windows.Forms.CheckBox
$chkStartup.Text = 'Start MultiHeadphone in background when Windows starts'
$chkStartup.Checked = $true
$chkStartup.Location = New-Object System.Drawing.Point(22, 108)
$chkStartup.Size = New-Object System.Drawing.Size(410, 24)
$form.Controls.Add($chkStartup)

$chkVirtual = New-Object System.Windows.Forms.CheckBox
$chkVirtual.Text = 'Add "MultiHeadphone" to Windows taskbar speaker list (VB-Cable)'
$chkVirtual.Checked = $true
$chkVirtual.Location = New-Object System.Drawing.Point(22, 136)
$chkVirtual.Size = New-Object System.Drawing.Size(415, 24)
$form.Controls.Add($chkVirtual)

$progress = New-Object System.Windows.Forms.ProgressBar
$progress.Location = New-Object System.Drawing.Point(22, 176)
$progress.Size = New-Object System.Drawing.Size(400, 20)
$progress.Minimum = 0
$progress.Maximum = 100
$progress.Value = 0
$form.Controls.Add($progress)

$stepLbl = New-Object System.Windows.Forms.Label
$stepLbl.Text = 'Ready to install.'
$stepLbl.Location = New-Object System.Drawing.Point(22, 202)
$stepLbl.Size = New-Object System.Drawing.Size(400, 20)
$stepLbl.ForeColor = [System.Drawing.Color]::FromArgb(80, 80, 80)
$form.Controls.Add($stepLbl)

$btnInstall = New-Object System.Windows.Forms.Button
$btnInstall.Location = New-Object System.Drawing.Point(212, 236)
$btnInstall.Size = New-Object System.Drawing.Size(120, 32)
$btnInstall.Font = New-Object System.Drawing.Font('Segoe UI', 9.25, [System.Drawing.FontStyle]::Bold)
$form.Controls.Add($btnInstall)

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
    $vb = Is-VbCableInstalled
    if ($m) {
        $statusLbl.Text = 'Status: MultiHeadphone is already installed (click Update to update it).'
        $btnInstall.Text = 'Update'
        $chkStartup.Checked = Is-StartupEnabled
    } else {
        $statusLbl.Text = 'Status: Not installed.'
        $btnInstall.Text = 'Install'
    }
    $chkVirtual.Text = if ($vb) { 'Add "MultiHeadphone" taskbar speaker (already installed)' } else { 'Add "MultiHeadphone" to Windows taskbar speaker list (VB-Cable)' }
}

$btnInstall.Add_Click({
    $btnInstall.Enabled = $false
    $btnClose.Enabled = $false
    $installedDriverNow = $false
    try {
        Set-Step 12 'Checking MultiHeadphone.exe...'
        if (-not (Test-Path $SourceExe)) {
            $buildScript = Join-Path $RootDir 'Build.ps1'
            if (Test-Path $buildScript) {
                Set-Step 20 'Building MultiHeadphone.exe...'
                & $buildScript -OutDir $RootDir | Out-Null
            }
        }
        if (-not (Test-Path $SourceExe)) { throw "MultiHeadphone.exe not found in $RootDir" }

        Set-Step 32 'Closing running MultiHeadphone...'
        Get-Process -Name MultiHeadphone -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 400

        Set-Step 48 'Installing MultiHeadphone...'
        New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
        Copy-Item -Path $SourceExe -Destination $AppExe -Force
        try { Unblock-File -Path $AppExe -ErrorAction SilentlyContinue } catch {}

        Set-Step 62 'Creating Start Menu & Desktop shortcuts...'
        $shell = New-Object -ComObject WScript.Shell
        $lnk = $shell.CreateShortcut($StartLnk)
        $lnk.TargetPath = $AppExe
        $lnk.WorkingDirectory = $InstallDir
        $lnk.Description = 'MultiHeadphone - Share audio across multiple devices'
        $lnk.IconLocation = "$AppExe,0"
        $lnk.Save()

        if ($chkDesktop.Checked) {
            $dlnk = $shell.CreateShortcut($DesktopLnk)
            $dlnk.TargetPath = $AppExe
            $dlnk.WorkingDirectory = $InstallDir
            $dlnk.Description = 'MultiHeadphone - Share audio across multiple devices'
            $dlnk.IconLocation = "$AppExe,0"
            $dlnk.Save()
        } else {
            Remove-Item $DesktopLnk -Force -ErrorAction SilentlyContinue
        }

        Set-Step 74 'Updating Windows startup & Installed apps...'
        if ($chkStartup.Checked) {
            New-Item -Path $RunKey -Force | Out-Null
            Set-ItemProperty -Path $RunKey -Name $RunName -Value "`"$AppExe`" --minimized"
        } else {
            Remove-ItemProperty -Path $RunKey -Name $RunName -ErrorAction SilentlyContinue
        }

        New-Item -Path $UninstallKey -Force | Out-Null
        $sizeKB = [int]((Get-Item $AppExe).Length / 1KB)
        Set-ItemProperty -Path $UninstallKey -Name DisplayName -Value 'MultiHeadphone'
        Set-ItemProperty -Path $UninstallKey -Name DisplayIcon -Value "$AppExe,0"
        Set-ItemProperty -Path $UninstallKey -Name DisplayVersion -Value '1.0.0'
        Set-ItemProperty -Path $UninstallKey -Name InstallLocation -Value $InstallDir
        Set-ItemProperty -Path $UninstallKey -Name UninstallString -Value "`"$UninstallBat`""
        Set-ItemProperty -Path $UninstallKey -Name EstimatedSize -Value $sizeKB -Type DWord
        Set-ItemProperty -Path $UninstallKey -Name NoModify -Value 1 -Type DWord
        Set-ItemProperty -Path $UninstallKey -Name NoRepair -Value 1 -Type DWord

        if ($chkVirtual.Checked) {
            if (-not (Is-VbCableInstalled)) {
                New-Item -ItemType Directory -Force -Path $DriverWorkDir | Out-Null
                $vbExe = Find-VbSetupExe
                if (-not $vbExe) {
                    $dir = Join-Path $DriverWorkDir 'vbcable'
                    if (Test-Path $BundledVbZip) {
                        Set-Step 82 'Extracting bundled VB-Audio Virtual Cable (offline)...'
                        Expand-Archive -Path $BundledVbZip -DestinationPath $dir -Force
                    } else {
                        Set-Step 82 'Downloading VB-Audio Virtual Cable...'
                        $zip = Join-Path $DriverWorkDir 'VBCABLE_Driver_Pack46.zip'
                        Invoke-WebRequest -Uri 'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip' -OutFile $zip -UserAgent 'Wget' -UseBasicParsing
                        Expand-Archive -Path $zip -DestinationPath $dir -Force
                    }
                    $vbExe = Join-Path $dir 'VBCABLE_Setup_x64.exe'
                }
                Set-Step 88 'Click "Install Driver" in the VB-Audio window...'
                Start-Process -FilePath $vbExe -WorkingDirectory (Split-Path $vbExe -Parent) -Verb RunAs -Wait
                $installedDriverNow = $true
                for ($i = 0; $i -lt 12 -and -not (Is-VbCableInstalled); $i++) { Start-Sleep -Milliseconds 800 }
            }
            if ($installedDriverNow -and (Is-VbCableInstalled)) {
                Set-Step 94 'Naming virtual speaker "MultiHeadphone"...'
                Start-Process -FilePath $AppExe -ArgumentList '--setup-virtual' -Verb RunAs -Wait -WindowStyle Hidden
            }
        }

        Set-Step 100 'Installation complete.'
        $isUpdate = ($btnInstall.Text -eq 'Update')
        $msg = if ($isUpdate) { "MultiHeadphone has been updated!`n`nLaunch MultiHeadphone now?" } else { "MultiHeadphone is installed!`n`n- Open it by searching `"MultiHeadphone`" in the Start Menu." }
        if (-not $isUpdate -and $chkVirtual.Checked) { $msg += "`n- Pick `"MultiHeadphone`" in your Windows taskbar speaker menu to stream." }
        if ($installedDriverNow) { $msg += "`n`nRestart your PC once if `"MultiHeadphone`" does not appear in the speaker list yet." }
        if (-not $isUpdate) { $msg += "`n`nLaunch MultiHeadphone now?" }
        $res = [System.Windows.Forms.MessageBox]::Show($form, $msg, 'MultiHeadphone Setup',
            [System.Windows.Forms.MessageBoxButtons]::YesNo, [System.Windows.Forms.MessageBoxIcon]::Information)
        if ($res -eq [System.Windows.Forms.DialogResult]::Yes) { Start-Process $AppExe }
        $form.Close()
    } catch {
        Set-Step 0 ("Error: " + $_.Exception.Message)
        Refresh-State
        $btnInstall.Enabled = $true
        $btnClose.Enabled = $true
        [System.Windows.Forms.MessageBox]::Show($form, $_.Exception.Message, 'Install Error',
            [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
    }
})

Refresh-State
[void]$form.ShowDialog()
