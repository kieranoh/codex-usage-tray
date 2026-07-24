$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$testRoot = Join-Path $env:TEMP ('CodexUsageTraySmoke-' + [Guid]::NewGuid().ToString('N'))
$installDirectory = Join-Path $testRoot 'install'
$shortcutDirectory = Join-Path $testRoot 'desktop'
$shortcutPath = Join-Path $shortcutDirectory 'Codex Usage Tray.lnk'
$installedExecutable = Join-Path $installDirectory 'CodexUsageTray.exe'

try {
    & (Join-Path $root 'install.ps1') `
        -DesktopShortcut Yes `
        -Launch No `
        -InstallDirectory $installDirectory `
        -ShortcutDirectory $shortcutDirectory

    if (-not (Test-Path -LiteralPath $installedExecutable)) {
        throw 'Installed executable was not created.'
    }
    if (-not (Test-Path -LiteralPath $shortcutPath)) {
        throw 'Desktop shortcut was not created.'
    }

    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($shortcutPath)
    if ($shortcut.TargetPath -ne $installedExecutable) {
        throw "Shortcut target mismatch: $($shortcut.TargetPath)"
    }

    Write-Host 'Install smoke test passed.' -ForegroundColor Green
}
finally {
    $resolvedTemp = [IO.Path]::GetFullPath($env:TEMP).TrimEnd('\') + '\'
    $resolvedTestRoot = [IO.Path]::GetFullPath($testRoot)
    if ($resolvedTestRoot.StartsWith($resolvedTemp, [StringComparison]::OrdinalIgnoreCase) -and
        (Test-Path -LiteralPath $resolvedTestRoot)) {
        Remove-Item -LiteralPath $resolvedTestRoot -Recurse -Force
    }
}
