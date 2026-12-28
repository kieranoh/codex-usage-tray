param([string]$Executable = (Join-Path $PSScriptRoot '..\dist\CodexUsageTray.exe'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$assembly = [Reflection.Assembly]::LoadFile([IO.Path]::GetFullPath($Executable))
$store = $assembly.GetType('CodexUsageTray.BadgePositionStore', $true)
$type = $assembly.GetType('CodexUsageTray.TrayApplicationContext', $true)
$flags = [Reflection.BindingFlags]'NonPublic,Instance'
$devices = [string[]]@(('test-' + [guid]::NewGuid().ToString()), ('test-' + [guid]::NewGuid().ToString()))
function Get-TrayField($field) {
    $type.GetField($field, $flags).GetValue($context)
}
function Assert-Polling([bool]$codex, [bool]$claude) {
    $type.GetMethod('RefreshActive', $flags).Invoke($context, $null)
    $type.GetField('nextClaudeRefresh', $flags).SetValue($context, [DateTime]::MinValue)
    $type.GetMethod('UpdateUi', $flags).Invoke($context, @($null, [EventArgs]::Empty))
    if (($null -ne (Get-TrayField 'monitor')) -ne $codex -or
        ($null -ne (Get-TrayField 'claudeStop')) -ne $claude -or
        (!$claude -and $null -ne (Get-TrayField 'claudeTask'))) { throw "Unexpected active monitors (Codex=$codex, Claude=$claude)" }
    if ((Get-TrayField 'codexRows')[0].Available -ne $codex -or
        (Get-TrayField 'claudeRows')[0].Available -ne $claude) { throw 'Incorrect menu sections' }
}
try {
    foreach ($mode in @('Claude','Codex')) {
        foreach ($device in $devices) { $store::SaveServices($device, $mode) }
        $ctor = $type.GetConstructors($flags)[0]
        $context = $ctor.Invoke((,$devices))
        try {
            Assert-Polling ($mode -eq 'Codex') ($mode -eq 'Claude')
            $badges = Get-TrayField 'badges'
            $other = if ($mode -eq 'Codex') { 'Claude' } else { 'Codex' }
            $badges[0].SetServices($other)
            $type.GetMethod('ApplyServices', $flags).Invoke($context, $null)
            Assert-Polling $true $true
            $badges[1].SetServices($other)
            $type.GetMethod('ApplyServices', $flags).Invoke($context, $null)
            Assert-Polling ($other -eq 'Codex') ($other -eq 'Claude')
        } finally {
            $context.ExitThread()
            $context.Dispose()
        }
    }
    Write-Output 'Service polling smoke test passed.'
} finally {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\CodexUsageTray\BadgeServices', $true)
    foreach ($device in $devices) {
        $store::Remove($device)
        if ($key) { $key.DeleteValue($device, $false) }
    }
    if ($key) { $key.Dispose() }
}
