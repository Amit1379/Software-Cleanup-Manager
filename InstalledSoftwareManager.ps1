#requires -version 5.1

<#
.SYNOPSIS
    Windows 11 Installed Software Manager

.DESCRIPTION
    Inventories traditional Win32 applications from:
      - HKLM 64-bit uninstall registry
      - HKLM 32-bit uninstall registry
      - Loaded user profiles / HKEY_USERS

    Features:
      - Search
      - Checkbox selection
      - Select All
      - Clear Selection
      - Sequential multi-uninstall
      - Single uninstall
      - MSI and EXE uninstall support
      - CSV export
      - Detailed logging
      - Session log
      - Open log
      - Refresh inventory

.NOTES
    Recommended: Run as Administrator.
    Compatible with Windows PowerShell 5.1 on Windows 11.
#>

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

# ============================================================
# CONFIGURATION / LOGGING
# ============================================================

$ScriptVersion = '4.2'
$LogFolder = Join-Path $env:ProgramData 'SoftwareInventory'

if (-not (Test-Path -LiteralPath $LogFolder)) {
    New-Item -Path $LogFolder -ItemType Directory -Force | Out-Null
}

$LogFile = Join-Path $LogFolder 'InstalledSoftwareManager.log'
$SessionLogFile = Join-Path $LogFolder ("Session_{0}.log" -f (Get-Date -Format 'yyyyMMdd_HHmmss'))

function Write-Log {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Message,

        [ValidateSet('INFO','WARNING','ERROR','SUCCESS')]
        [string]$Level = 'INFO'
    )

    try {
        $line = '{0} [{1}] [{2}] [{3}] {4}' -f `
            (Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff'),
            $Level,
            $env:COMPUTERNAME,
            $env:USERNAME,
            $Message

        Add-Content -LiteralPath $LogFile -Value $line -Encoding UTF8
        Add-Content -LiteralPath $SessionLogFile -Value $line -Encoding UTF8
    }
    catch {
        # Logging failure must not stop the GUI.
    }
}

function Test-IsAdministrator {
    try {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object Security.Principal.WindowsPrincipal($identity)
        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    }
    catch {
        return $false
    }
}

$IsAdministrator = Test-IsAdministrator

Write-Log '============================================================'
Write-Log "Installed Software Manager started. Version=$ScriptVersion"
Write-Log "Computer=$env:COMPUTERNAME User=$env:USERNAME"
Write-Log "Administrator=$IsAdministrator"
Write-Log "PowerShell=$($PSVersionTable.PSVersion)"
Write-Log "LogFile=$LogFile"
Write-Log "SessionLog=$SessionLogFile"
Write-Log '============================================================'

# ============================================================
# INVENTORY
# ============================================================

function Get-InstalledSoftware {
    Write-Log 'Starting software inventory scan.'

    $software = New-Object System.Collections.Generic.List[object]

    $registrySources = @(
        [PSCustomObject]@{
            Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
            Scope = 'Machine 64-bit'
        },
        [PSCustomObject]@{
            Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
            Scope = 'Machine 32-bit'
        }
    )

    foreach ($source in $registrySources) {
        try {
            $items = Get-ItemProperty -Path $source.Path -ErrorAction SilentlyContinue

            foreach ($item in $items) {
                if ([string]::IsNullOrWhiteSpace([string]$item.DisplayName)) {
                    continue
                }

                if ($item.SystemComponent -eq 1) {
                    continue
                }

                if ($item.ParentKeyName) {
                    continue
                }

                $software.Add([PSCustomObject]@{
                    Name             = [string]$item.DisplayName
                    Version          = [string]$item.DisplayVersion
                    Publisher        = [string]$item.Publisher
                    InstallDate      = [string]$item.InstallDate
                    Scope            = $source.Scope
                    InstallLocation  = [string]$item.InstallLocation
                    UninstallString  = [string]$item.UninstallString
                    QuietUninstall   = [string]$item.QuietUninstallString
                    ModifyString     = [string]$item.ModifyPath
                    RegistryPath     = [string]$item.PSPath
                    WindowsInstaller = $item.WindowsInstaller
                })
            }
        }
        catch {
            Write-Log "Failed scanning $($source.Path): $($_.Exception.Message)" 'ERROR'
        }
    }

    # Per-user uninstall entries in loaded user hives.
    try {
        $userSids = Get-ChildItem -Path 'Registry::HKEY_USERS' -ErrorAction SilentlyContinue |
            Where-Object { $_.PSChildName -match '^S-\d-\d+-(\d+-){1,14}\d+$' }

        foreach ($sid in $userSids) {
            $userPath = "Registry::$($sid.Name)\Software\Microsoft\Windows\CurrentVersion\Uninstall\*"

            try {
                $items = Get-ItemProperty -Path $userPath -ErrorAction SilentlyContinue

                foreach ($item in $items) {
                    if ([string]::IsNullOrWhiteSpace([string]$item.DisplayName)) {
                        continue
                    }

                    if ($item.SystemComponent -eq 1) {
                        continue
                    }

                    $software.Add([PSCustomObject]@{
                        Name             = [string]$item.DisplayName
                        Version          = [string]$item.DisplayVersion
                        Publisher        = [string]$item.Publisher
                        InstallDate      = [string]$item.InstallDate
                        Scope            = 'User'
                        InstallLocation  = [string]$item.InstallLocation
                        UninstallString  = [string]$item.UninstallString
                        QuietUninstall   = [string]$item.QuietUninstallString
                        ModifyString     = [string]$item.ModifyPath
                        RegistryPath     = [string]$item.PSPath
                        WindowsInstaller = $item.WindowsInstaller
                    })
                }
            }
            catch {
                Write-Log "Failed scanning user hive $userPath : $($_.Exception.Message)" 'WARNING'
            }
        }
    }
    catch {
        Write-Log "Failed scanning HKEY_USERS: $($_.Exception.Message)" 'ERROR'
    }

    $result = @(
        $software |
            Sort-Object Name, Version, Publisher, Scope, RegistryPath |
            Group-Object Name, Version, Publisher, Scope |
            ForEach-Object { $_.Group | Select-Object -First 1 }
    )

    Write-Log "Inventory completed. Applications found=$($result.Count)" 'SUCCESS'
    return $result
}

# ============================================================
# UNINSTALL COMMAND EXECUTION
# ============================================================

function Invoke-UninstallCommand {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Command
    )

    $Command = $Command.Trim()

    if ([string]::IsNullOrWhiteSpace($Command)) {
        throw 'Uninstall command is empty.'
    }

    Write-Log "Registered uninstall command: $Command"

    # MSIEXEC
    if ($Command -match '(?i)(^|\s)msiexec(\.exe)?(\s|$)') {
        $arguments = $Command -replace '(?i)^.*?msiexec(\.exe)?\s*', ''

        # Convert /I to /X where it is an MSI product uninstall.
        $arguments = $arguments -replace '(?i)(^|\s)/I(?=\s|{)', '$1/X'
        $arguments = $arguments -replace '(?i)(^|\s)/I(?={)', '$1/X'

        if ($arguments -notmatch '(?i)(/quiet|/qn|/qb)') {
            $arguments += ' /qn'
        }

        if ($arguments -notmatch '(?i)/norestart') {
            $arguments += ' /norestart'
        }

        Write-Log "Executing: msiexec.exe $arguments"

        $process = Start-Process `
            -FilePath 'msiexec.exe' `
            -ArgumentList $arguments `
            -Wait `
            -PassThru `
            -ErrorAction Stop

        return $process.ExitCode
    }

    # EXE / other registered uninstaller.
    $exePath = $null
    $arguments = ''

    if ($Command -match '^\s*"([^"]+)"\s*(.*)$') {
        $exePath = $Matches[1]
        $arguments = $Matches[2]
    }
    elseif ($Command -match '^\s*(.+?\.exe)(?:\s+(.*))?$') {
        $exePath = $Matches[1]
        $arguments = $Matches[2]
    }
    else {
        $parts = $Command -split '\s+', 2
        $exePath = $parts[0]

        if ($parts.Count -gt 1) {
            $arguments = $parts[1]
        }
    }

    $exePath = [Environment]::ExpandEnvironmentVariables($exePath.Trim('"'))
    $arguments = [Environment]::ExpandEnvironmentVariables([string]$arguments)

    if (-not (Test-Path -LiteralPath $exePath)) {
        throw "Uninstaller executable not found: $exePath"
    }

    Write-Log "Executable=$exePath"
    Write-Log "Arguments=$arguments"

    # Start-Process throws if -ArgumentList is an empty string, so only
    # pass it when there are real arguments.
    if ([string]::IsNullOrWhiteSpace($arguments)) {
        $process = Start-Process `
            -FilePath $exePath `
            -Wait `
            -PassThru `
            -ErrorAction Stop
    }
    else {
        $process = Start-Process `
            -FilePath $exePath `
            -ArgumentList $arguments `
            -Wait `
            -PassThru `
            -ErrorAction Stop
    }

    return $process.ExitCode
}

# ============================================================
# UNINSTALL ONE APPLICATION
# ============================================================

function Uninstall-OneApplication {
    param(
        [Parameter(Mandatory = $true)]
        [PSCustomObject]$Application
    )

    $name = $Application.Name
    $version = $Application.Version
    $publisher = $Application.Publisher

    Write-Log '------------------------------------------------------------'
    Write-Log "Starting uninstall: $name"
    Write-Log "Version=$version"
    Write-Log "Publisher=$publisher"
    Write-Log "Scope=$($Application.Scope)"

    $command = $Application.QuietUninstall

    if ([string]::IsNullOrWhiteSpace($command)) {
        $command = $Application.UninstallString
    }

    if ([string]::IsNullOrWhiteSpace($command)) {
        Write-Log "No uninstall command found for $name" 'ERROR'

        return [PSCustomObject]@{
            Name = $name
            Version = $version
            Result = 'FAILED'
            ExitCode = 'N/A'
            Message = 'No uninstall command found.'
        }
    }

    $startTime = Get-Date

    try {
        $exitCode = Invoke-UninstallCommand -Command $command
        $duration = ((Get-Date) - $startTime).TotalSeconds

        Write-Log "ExitCode=$exitCode"
        Write-Log "DurationSeconds=$([math]::Round($duration,2))"

        if ($exitCode -eq 0) {
            Write-Log "UNINSTALL SUCCESS: $name" 'SUCCESS'
            return [PSCustomObject]@{
                Name = $name
                Version = $version
                Result = 'SUCCESS'
                ExitCode = $exitCode
                Message = 'Uninstall completed successfully.'
            }
        }

        if ($exitCode -eq 3010) {
            Write-Log "UNINSTALL SUCCESS - RESTART REQUIRED: $name" 'SUCCESS'
            return [PSCustomObject]@{
                Name = $name
                Version = $version
                Result = 'SUCCESS - RESTART REQUIRED'
                ExitCode = $exitCode
                Message = 'Uninstall completed. Restart required.'
            }
        }

        if ($exitCode -eq 1641) {
            Write-Log "UNINSTALL SUCCESS - RESTART INITIATED: $name" 'SUCCESS'
            return [PSCustomObject]@{
                Name = $name
                Version = $version
                Result = 'SUCCESS - RESTART INITIATED'
                ExitCode = $exitCode
                Message = 'Uninstall completed. Restart was initiated.'
            }
        }

        if ($exitCode -eq 1605) {
            Write-Log "ALREADY UNINSTALLED: $name" 'WARNING'
            return [PSCustomObject]@{
                Name = $name
                Version = $version
                Result = 'ALREADY UNINSTALLED'
                ExitCode = $exitCode
                Message = 'Application already appears to be uninstalled.'
            }
        }

        Write-Log "UNINSTALL FAILED: $name ExitCode=$exitCode" 'ERROR'

        return [PSCustomObject]@{
            Name = $name
            Version = $version
            Result = 'FAILED'
            ExitCode = $exitCode
            Message = "Uninstall returned exit code $exitCode."
        }
    }
    catch {
        Write-Log "UNINSTALL EXCEPTION: $name : $($_.Exception.Message)" 'ERROR'

        return [PSCustomObject]@{
            Name = $name
            Version = $version
            Result = 'FAILED'
            ExitCode = 'Exception'
            Message = $_.Exception.Message
        }
    }
}

# ============================================================
# GUI
# ============================================================

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Windows 11 - Installed Software Manager'
$form.Size = New-Object System.Drawing.Size(1280,780)
$form.MinimumSize = New-Object System.Drawing.Size(1050,620)
$form.StartPosition = 'CenterScreen'
$form.Font = New-Object System.Drawing.Font('Segoe UI', 9)

# Search
$lblSearch = New-Object System.Windows.Forms.Label
$lblSearch.Location = New-Object System.Drawing.Point(15,15)
$lblSearch.Size = New-Object System.Drawing.Size(55,25)
$lblSearch.Text = 'Search:'
$form.Controls.Add($lblSearch)

$txtSearch = New-Object System.Windows.Forms.TextBox
$txtSearch.Location = New-Object System.Drawing.Point(75,12)
$txtSearch.Size = New-Object System.Drawing.Size(250,27)
$form.Controls.Add($txtSearch)

# Refresh
$btnRefresh = New-Object System.Windows.Forms.Button
$btnRefresh.Location = New-Object System.Drawing.Point(335,10)
$btnRefresh.Size = New-Object System.Drawing.Size(85,30)
$btnRefresh.Text = 'Refresh'
$form.Controls.Add($btnRefresh)

# Select All
$btnSelectAll = New-Object System.Windows.Forms.Button
$btnSelectAll.Location = New-Object System.Drawing.Point(430,10)
$btnSelectAll.Size = New-Object System.Drawing.Size(95,30)
$btnSelectAll.Text = 'Select All'
$form.Controls.Add($btnSelectAll)

# Clear
$btnClear = New-Object System.Windows.Forms.Button
$btnClear.Location = New-Object System.Drawing.Point(535,10)
$btnClear.Size = New-Object System.Drawing.Size(110,30)
$btnClear.Text = 'Clear Selection'
$form.Controls.Add($btnClear)

# Uninstall selected
$btnUninstallSelected = New-Object System.Windows.Forms.Button
$btnUninstallSelected.Location = New-Object System.Drawing.Point(655,10)
$btnUninstallSelected.Size = New-Object System.Drawing.Size(145,30)
$btnUninstallSelected.Text = 'Uninstall Selected'
$form.Controls.Add($btnUninstallSelected)

# Export
$btnExport = New-Object System.Windows.Forms.Button
$btnExport.Location = New-Object System.Drawing.Point(810,10)
$btnExport.Size = New-Object System.Drawing.Size(95,30)
$btnExport.Text = 'Export CSV'
$form.Controls.Add($btnExport)

# Open log
$btnOpenLog = New-Object System.Windows.Forms.Button
$btnOpenLog.Location = New-Object System.Drawing.Point(915,10)
$btnOpenLog.Size = New-Object System.Drawing.Size(90,30)
$btnOpenLog.Text = 'Open Log'
$form.Controls.Add($btnOpenLog)

# Single uninstall
$btnUninstall = New-Object System.Windows.Forms.Button
$btnUninstall.Location = New-Object System.Drawing.Point(1015,10)
$btnUninstall.Size = New-Object System.Drawing.Size(105,30)
$btnUninstall.Text = 'Uninstall'
$form.Controls.Add($btnUninstall)

# Status
$lblStatus = New-Object System.Windows.Forms.Label
$lblStatus.Location = New-Object System.Drawing.Point(1130,15)
$lblStatus.Size = New-Object System.Drawing.Size(120,25)
$lblStatus.Text = 'Loading...'
$form.Controls.Add($lblStatus)

# ============================================================
# DATAGRIDVIEW
# ============================================================

$Grid = New-Object System.Windows.Forms.DataGridView
$Grid.Location = New-Object System.Drawing.Point(15,50)
$Grid.Size = New-Object System.Drawing.Size(1235,625)
$Grid.Anchor = (
    [System.Windows.Forms.AnchorStyles]::Top `
    -bor [System.Windows.Forms.AnchorStyles]::Bottom `
    -bor [System.Windows.Forms.AnchorStyles]::Left `
    -bor [System.Windows.Forms.AnchorStyles]::Right
)

$Grid.ReadOnly = $false
$Grid.AllowUserToAddRows = $false
$Grid.AllowUserToDeleteRows = $false
$Grid.AllowUserToResizeRows = $false
$Grid.RowHeadersVisible = $false
$Grid.SelectionMode = [System.Windows.Forms.DataGridViewSelectionMode]::FullRowSelect
$Grid.MultiSelect = $false
$Grid.AutoGenerateColumns = $false
$Grid.AllowUserToOrderColumns = $true
$Grid.BackgroundColor = [System.Drawing.SystemColors]::Window
$Grid.BorderStyle = [System.Windows.Forms.BorderStyle]::FixedSingle

# Checkbox column
$ColumnCheck = New-Object System.Windows.Forms.DataGridViewCheckBoxColumn
$ColumnCheck.Name = 'Selected'
$ColumnCheck.HeaderText = '✓'
$ColumnCheck.Width = 45
$ColumnCheck.ReadOnly = $false
$ColumnCheck.SortMode = [System.Windows.Forms.DataGridViewColumnSortMode]::NotSortable
[void]$Grid.Columns.Add($ColumnCheck)

# Application name
$ColumnName = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
$ColumnName.Name = 'Name'
$ColumnName.HeaderText = 'Application Name'
$ColumnName.Width = 270
$ColumnName.ReadOnly = $true
[void]$Grid.Columns.Add($ColumnName)

# Version
$ColumnVersion = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
$ColumnVersion.Name = 'Version'
$ColumnVersion.HeaderText = 'Version'
$ColumnVersion.Width = 120
$ColumnVersion.ReadOnly = $true
[void]$Grid.Columns.Add($ColumnVersion)

# Publisher
$ColumnPublisher = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
$ColumnPublisher.Name = 'Publisher'
$ColumnPublisher.HeaderText = 'Publisher'
$ColumnPublisher.Width = 190
$ColumnPublisher.ReadOnly = $true
[void]$Grid.Columns.Add($ColumnPublisher)

# Install date
$ColumnDate = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
$ColumnDate.Name = 'InstallDate'
$ColumnDate.HeaderText = 'Install Date'
$ColumnDate.Width = 100
$ColumnDate.ReadOnly = $true
[void]$Grid.Columns.Add($ColumnDate)

# Scope
$ColumnScope = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
$ColumnScope.Name = 'Scope'
$ColumnScope.HeaderText = 'Scope'
$ColumnScope.Width = 110
$ColumnScope.ReadOnly = $true
[void]$Grid.Columns.Add($ColumnScope)

# Install location
$ColumnLocation = New-Object System.Windows.Forms.DataGridViewTextBoxColumn
$ColumnLocation.Name = 'InstallLocation'
$ColumnLocation.HeaderText = 'Install Location'
$ColumnLocation.AutoSizeMode = [System.Windows.Forms.DataGridViewAutoSizeColumnMode]::Fill
$ColumnLocation.ReadOnly = $true
[void]$Grid.Columns.Add($ColumnLocation)

# Commit a checkbox change immediately. Without this, a clicked checkbox
# stays in edit mode and its cell Value still reads the OLD value when
# "Uninstall Selected" collects the checked rows.
$Grid.Add_CurrentCellDirtyStateChanged({
    if ($Grid.IsCurrentCellDirty) {
        $Grid.CommitEdit([System.Windows.Forms.DataGridViewDataErrorContexts]::Commit)
    }
})

$form.Controls.Add($Grid)

# Bottom information
$lblInfo = New-Object System.Windows.Forms.Label
$lblInfo.Location = New-Object System.Drawing.Point(15,685)
$lblInfo.Size = New-Object System.Drawing.Size(1230,50)
$lblInfo.Anchor = (
    [System.Windows.Forms.AnchorStyles]::Bottom `
    -bor [System.Windows.Forms.AnchorStyles]::Left
)

if ($IsAdministrator) {
    $adminText = 'Administrator: YES'
}
else {
    $adminText = 'Administrator: NO - Run PowerShell as Administrator for best results'
}

$lblInfo.Text = "$adminText`r`nLog: $LogFile"
$form.Controls.Add($lblInfo)

$Global:SoftwareList = @()

# ============================================================
# GRID UPDATE
# ============================================================

function Update-Grid {
    try {
        $searchText = $txtSearch.Text.Trim()

        if ([string]::IsNullOrWhiteSpace($searchText)) {
            $filtered = @($Global:SoftwareList)
        }
        else {
            $filtered = @(
                $Global:SoftwareList | Where-Object {
                    $_.Name -like "*$searchText*" -or
                    $_.Publisher -like "*$searchText*" -or
                    $_.Version -like "*$searchText*" -or
                    $_.InstallLocation -like "*$searchText*"
                }
            )
        }

        $Grid.Rows.Clear()

        foreach ($app in $filtered) {
            $rowIndex = $Grid.Rows.Add()
            $row = $Grid.Rows[$rowIndex]

            $row.Cells['Selected'].Value = $false
            $row.Cells['Name'].Value = $app.Name
            $row.Cells['Version'].Value = $app.Version
            $row.Cells['Publisher'].Value = $app.Publisher
            $row.Cells['InstallDate'].Value = $app.InstallDate
            $row.Cells['Scope'].Value = $app.Scope
            $row.Cells['InstallLocation'].Value = $app.InstallLocation

            # Store the complete software object on the row.
            $row.Tag = $app
        }

        $lblStatus.Text = "$($filtered.Count) found"
        Write-Log "Grid updated. Search='$searchText'. Displayed=$($filtered.Count)"
    }
    catch {
        Write-Log "Grid update failed: $($_.Exception.Message)" 'ERROR'
    }
}

# ============================================================
# LOAD / REFRESH
# ============================================================

function Load-Software {
    try {
        $form.Cursor = [System.Windows.Forms.Cursors]::WaitCursor
        $lblStatus.Text = 'Scanning...'
        [System.Windows.Forms.Application]::DoEvents()

        $Global:SoftwareList = @(Get-InstalledSoftware)
        Update-Grid

        $lblStatus.Text = "$($Global:SoftwareList.Count) found"
    }
    catch {
        Write-Log "Inventory loading failed: $($_.Exception.Message)" 'ERROR'

        [System.Windows.Forms.MessageBox]::Show(
            "Software inventory scan failed.`r`n`r`n$($_.Exception.Message)",
            'Inventory Error',
            'OK',
            'Error'
        ) | Out-Null
    }
    finally {
        $form.Cursor = [System.Windows.Forms.Cursors]::Default
    }
}

# ============================================================
# SEARCH EVENT
# ============================================================

$txtSearch.Add_TextChanged({
    Update-Grid
})

# ============================================================
# SELECT ALL
# ============================================================

$btnSelectAll.Add_Click({
    Write-Log 'Select All clicked.'

    foreach ($row in $Grid.Rows) {
        $row.Cells['Selected'].Value = $true
    }

    $Grid.Refresh()
})

# ============================================================
# CLEAR SELECTION
# ============================================================

$btnClear.Add_Click({
    Write-Log 'Clear Selection clicked.'

    foreach ($row in $Grid.Rows) {
        $row.Cells['Selected'].Value = $false
    }

    $Grid.Refresh()
})

# ============================================================
# REFRESH
# ============================================================

$btnRefresh.Add_Click({
    Write-Log 'Refresh clicked.'
    Load-Software
})

# ============================================================
# GET CHECKED APPLICATIONS
# ============================================================

function Get-CheckedApplications {
    # Flush any pending checkbox edit so the last-clicked box counts too.
    [void]$Grid.EndEdit()

    $selected = @()

    foreach ($row in $Grid.Rows) {
        if ($row.Cells['Selected'].Value -eq $true) {
            if ($null -ne $row.Tag) {
                $selected += $row.Tag
            }
        }
    }

    # Emit the items; callers wrap the call in @() to get a flat array
    # whether zero, one, or many rows are checked.
    return $selected
}

# ============================================================
# MULTI UNINSTALL
# ============================================================

$btnUninstallSelected.Add_Click({
    try {

    $selectedApps = @(Get-CheckedApplications)
    $count = $selectedApps.Count

    if ($count -eq 0) {
        [System.Windows.Forms.MessageBox]::Show(
            'Please select one or more applications using the checkboxes.',
            'No Applications Selected',
            'OK',
            'Warning'
        ) | Out-Null
        return
    }

    Write-Log '============================================================'
    Write-Log "MULTI-UNINSTALL REQUEST. Count=$count"

    foreach ($app in $selectedApps) {
        Write-Log "Selected: $($app.Name) | $($app.Version) | $($app.Publisher)"
    }

    $confirmText = "The following $count application(s) will be uninstalled one by one:`r`n`r`n"

    foreach ($app in $selectedApps) {
        $confirmText += "- $($app.Name) $($app.Version)`r`n"
    }

    $confirmText += "`r`nIf one application fails, the script will continue with the next."
    $confirmText += "`r`n`r`nDo you want to continue?"

    $confirmation = [System.Windows.Forms.MessageBox]::Show(
        $confirmText,
        'Confirm Multiple Uninstall',
        'YesNo',
        'Warning'
    )

    if ($confirmation -ne [System.Windows.Forms.DialogResult]::Yes) {
        Write-Log 'Multi-uninstall cancelled by user.' 'WARNING'
        return
    }

    # Disable controls while processing.
    $controls = @(
        $btnUninstallSelected,
        $btnUninstall,
        $btnRefresh,
        $btnSelectAll,
        $btnClear,
        $btnExport
    )

    foreach ($control in $controls) {
        $control.Enabled = $false
    }

    $results = @()
    $total = $selectedApps.Count
    $current = 0

    try {
        foreach ($app in $selectedApps) {
            $current++

            $lblStatus.Text = "Uninstalling $current of $total..."
            [System.Windows.Forms.Application]::DoEvents()

            Write-Log "MULTI-UNINSTALL $current/$total : $($app.Name)"

            $result = Uninstall-OneApplication -Application $app
            $results += $result

            # Give the uninstaller a moment before starting the next item.
            Start-Sleep -Seconds 1
            [System.Windows.Forms.Application]::DoEvents()
        }
    }
    finally {
        foreach ($control in $controls) {
            $control.Enabled = $true
        }
    }

    $successCount = @(
        $results | Where-Object { $_.Result -like 'SUCCESS*' }
    ).Count

    $failedCount = @(
        $results | Where-Object { $_.Result -eq 'FAILED' }
    ).Count

    $alreadyCount = @(
        $results | Where-Object { $_.Result -eq 'ALREADY UNINSTALLED' }
    ).Count

    Write-Log "MULTI-UNINSTALL COMPLETED. Total=$total Success=$successCount Failed=$failedCount AlreadyUninstalled=$alreadyCount"
    Write-Log '============================================================'

    $failedDetail = ''

    foreach ($result in $results) {
        if ($result.Result -eq 'FAILED') {
            $failedDetail += "- $($result.Name): $($result.Message)`r`n"
        }
    }

    $summary = @"
Multiple uninstall completed.

Total selected: $total
Successful: $successCount
Failed: $failedCount
Already uninstalled: $alreadyCount
"@

    if ($failedDetail) {
        $summary += "`r`n`r`nFailures:`r`n$failedDetail"
    }

    $summary += "`r`n`r`nSession log:`r`n$SessionLogFile"

    [System.Windows.Forms.MessageBox]::Show(
        $summary,
        'Uninstall Summary',
        'OK',
        'Information'
    ) | Out-Null

    # Clear checkboxes.
    foreach ($row in $Grid.Rows) {
        $row.Cells['Selected'].Value = $false
    }

    # Refresh inventory.
    Load-Software

    }
    catch {
        $position = ''
        if ($_.InvocationInfo) {
            $position = $_.InvocationInfo.PositionMessage
        }

        Write-Log "MULTI-UNINSTALL HANDLER ERROR: $($_.Exception.Message) $position" 'ERROR'

        [System.Windows.Forms.MessageBox]::Show(
            "Uninstall Selected failed with an unexpected error:`r`n`r`n$($_.Exception.Message)`r`n`r`n$position",
            'Uninstall Selected Error',
            'OK',
            'Error'
        ) | Out-Null
    }
})

# ============================================================
# GET CURRENT ROW APPLICATION
# ============================================================

function Get-CurrentApplication {
    if ($Grid.SelectedRows.Count -eq 0) {
        return $null
    }

    return $Grid.SelectedRows[0].Tag
}

# ============================================================
# SINGLE UNINSTALL
# ============================================================

$btnUninstall.Add_Click({
    $app = Get-CurrentApplication

    if ($null -eq $app) {
        [System.Windows.Forms.MessageBox]::Show(
            'Please select an application first.',
            'No Application Selected',
            'OK',
            'Warning'
        ) | Out-Null
        return
    }

    $confirmText = @"
Are you sure you want to uninstall:

$($app.Name)

Version: $($app.Version)
Publisher: $($app.Publisher)
Scope: $($app.Scope)
"@

    $confirmation = [System.Windows.Forms.MessageBox]::Show(
        $confirmText,
        'Confirm Uninstall',
        'YesNo',
        'Warning'
    )

    if ($confirmation -ne [System.Windows.Forms.DialogResult]::Yes) {
        Write-Log "Single uninstall cancelled: $($app.Name)" 'WARNING'
        return
    }

    Write-Log "Single uninstall confirmed: $($app.Name)"

    $result = Uninstall-OneApplication -Application $app

    [System.Windows.Forms.MessageBox]::Show(
        "$($app.Name)`r`n`r`nResult: $($result.Result)`r`nExit Code: $($result.ExitCode)`r`n`r`n$($result.Message)",
        'Uninstall Result',
        'OK',
        $(if ($result.Result -eq 'FAILED') { 'Warning' } else { 'Information' })
    ) | Out-Null

    Load-Software
})

# ============================================================
# DOUBLE-CLICK UNINSTALL
# ============================================================

$Grid.Add_CellDoubleClick({
    param($sender, $event)

    if ($event.RowIndex -lt 0) {
        return
    }

    # Do not double-click uninstall when clicking the checkbox.
    if ($event.ColumnIndex -eq 0) {
        return
    }

    $app = $Grid.Rows[$event.RowIndex].Tag

    if ($null -eq $app) {
        return
    }

    $confirmText = @"
Are you sure you want to uninstall:

$($app.Name)

Version: $($app.Version)
Publisher: $($app.Publisher)
Scope: $($app.Scope)
"@

    $confirmation = [System.Windows.Forms.MessageBox]::Show(
        $confirmText,
        'Confirm Uninstall',
        'YesNo',
        'Warning'
    )

    if ($confirmation -eq [System.Windows.Forms.DialogResult]::Yes) {
        Write-Log "Double-click uninstall confirmed: $($app.Name)"
        [void](Uninstall-OneApplication -Application $app)
        Load-Software
    }
    else {
        Write-Log "Double-click uninstall cancelled: $($app.Name)" 'WARNING'
    }
})

# ============================================================
# EXPORT CSV
# ============================================================

$btnExport.Add_Click({
    try {
        $dialog = New-Object System.Windows.Forms.SaveFileDialog
        $dialog.Title = 'Export Installed Software'
        $dialog.Filter = 'CSV files (*.csv)|*.csv|All files (*.*)|*.*'
        $dialog.FileName = "InstalledSoftware_{0}_{1}.csv" -f `
            $env:COMPUTERNAME,
            (Get-Date -Format 'yyyyMMdd_HHmmss')

        if ($dialog.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
            $Global:SoftwareList |
                Select-Object Name, Version, Publisher, InstallDate, Scope, InstallLocation, UninstallString |
                Export-Csv -LiteralPath $dialog.FileName -NoTypeInformation -Encoding UTF8

            Write-Log "CSV export completed: $($dialog.FileName)" 'SUCCESS'

            [System.Windows.Forms.MessageBox]::Show(
                "Export completed:`r`n`r`n$($dialog.FileName)",
                'Export Complete',
                'OK',
                'Information'
            ) | Out-Null
        }
    }
    catch {
        Write-Log "CSV export failed: $($_.Exception.Message)" 'ERROR'

        [System.Windows.Forms.MessageBox]::Show(
            "CSV export failed.`r`n`r`n$($_.Exception.Message)",
            'Export Error',
            'OK',
            'Error'
        ) | Out-Null
    }
})

# ============================================================
# OPEN LOG
# ============================================================

$btnOpenLog.Add_Click({
    try {
        Write-Log 'Open Log clicked.'

        if (Test-Path -LiteralPath $SessionLogFile) {
            Start-Process -FilePath 'notepad.exe' -ArgumentList "`"$SessionLogFile`""
        }
        else {
            Start-Process -FilePath 'notepad.exe' -ArgumentList "`"$LogFile`""
        }
    }
    catch {
        [System.Windows.Forms.MessageBox]::Show(
            "Unable to open the log.`r`n`r`n$LogFile",
            'Log Error',
            'OK',
            'Error'
        ) | Out-Null
    }
})

# ============================================================
# FORM CLOSE
# ============================================================

$form.Add_FormClosing({
    Write-Log 'Installed Software Manager closed.'
    Write-Log '============================================================'
})

# ============================================================
# INITIAL LOAD / START GUI
# ============================================================

Load-Software
[void]$form.ShowDialog()
