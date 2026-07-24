param(
    [ValidateSet('Ask', 'Yes', 'No')]
    [string]$DesktopShortcut = 'Ask',

    [ValidateSet('Ask', 'Yes', 'No')]
    [string]$Launch = 'Ask',

    [string]$InstallDirectory = '',

    [string]$ShortcutDirectory = ''
)

$ErrorActionPreference = 'Stop'

function Read-YesNo {
    param(
        [string]$Message,
        [bool]$DefaultYes
    )

    $suffix = if ($DefaultYes) { '[Y/n]' } else { '[y/N]' }
    while ($true) {
        $answer = Read-Host "$Message $suffix"
        if ([string]::IsNullOrWhiteSpace($answer)) {
            return $DefaultYes
        }

        switch ($answer.Trim().ToLowerInvariant()) {
            'y' { return $true }
            'yes' { return $true }
            'n' { return $false }
            'no' { return $false }
            default { Write-Host 'Please enter Y or N.' -ForegroundColor Yellow }
        }
    }
}

function Resolve-Choice {
    param(
        [string]$Choice,
        [string]$Message,
        [bool]$DefaultYes
    )

    if ($Choice -eq 'Yes') { return $true }
    if ($Choice -eq 'No') { return $false }
    return Read-YesNo -Message $Message -DefaultYes $DefaultYes
}

$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$buildScript = Join-Path $root 'build.ps1'
$builtExecutable = Join-Path $root 'dist\CodexUsageTray.exe'

if ([string]::IsNullOrWhiteSpace($InstallDirectory)) {
    $InstallDirectory = Join-Path $env:LOCALAPPDATA 'CodexUsageTray'
}
if ([string]::IsNullOrWhiteSpace($ShortcutDirectory)) {
    $ShortcutDirectory = [Environment]::GetFolderPath('Desktop')
}

$installedExecutable = Join-Path $InstallDirectory 'CodexUsageTray.exe'

Write-Host ''
Write-Host 'Starting Codex Usage Tray setup.' -ForegroundColor Cyan
Write-Host "Install location: $InstallDirectory"
Write-Host ''

& $buildScript
if ($LASTEXITCODE -ne 0) {
    throw "Build failed with exit code $LASTEXITCODE."
}

New-Item -ItemType Directory -Path $InstallDirectory -Force | Out-Null

$runningInstalled = Get-CimInstance Win32_Process -Filter "Name='CodexUsageTray.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.ExecutablePath -eq $installedExecutable }
foreach ($process in $runningInstalled) {
    Stop-Process -Id $process.ProcessId -Force
}

Copy-Item -LiteralPath $builtExecutable -Destination $installedExecutable -Force

$createShortcut = Resolve-Choice -Choice $DesktopShortcut `
    -Message 'Create a desktop shortcut?' `
    -DefaultYes $true

$shortcutPath = Join-Path $ShortcutDirectory 'Codex Usage Tray.lnk'
if ($createShortcut) {
    New-Item -ItemType Directory -Path $ShortcutDirectory -Force | Out-Null
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    $shortcut.TargetPath = $installedExecutable
    $shortcut.WorkingDirectory = $InstallDirectory
    $shortcut.Description = 'Show Codex usage limits and reset credits'
    $shortcut.IconLocation = "$installedExecutable,0"
    $shortcut.WindowStyle = 7
    $shortcut.Save()
    Write-Host "Shortcut created: $shortcutPath" -ForegroundColor Green
}

$launchNow = Resolve-Choice -Choice $Launch `
    -Message 'Launch Codex Usage Tray now?' `
    -DefaultYes $true

if ($launchNow) {
    Start-Process -FilePath $installedExecutable
}

$codexCommand = Get-Command codex.exe, codex.cmd, codex.ps1 -ErrorAction SilentlyContinue |
    Select-Object -First 1
$npmCodex = Join-Path $env:APPDATA 'npm\codex.cmd'
if ($null -eq $codexCommand -and -not (Test-Path -LiteralPath $npmCodex)) {
    Write-Warning 'Codex CLI was not found. Install Codex CLI, then run the app again.'
}

Write-Host ''
Write-Host 'Setup completed.' -ForegroundColor Green
Write-Host "Executable: $installedExecutable"
if ($createShortcut) {
    Write-Host "Shortcut: $shortcutPath"
}
