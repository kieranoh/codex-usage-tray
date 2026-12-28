param([string]$Executable = (Join-Path $PSScriptRoot '..\dist\CodexUsageTray.exe'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class PositionTestNative {
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out Rect rect);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
}
'@
$assembly = [Reflection.Assembly]::LoadFile([IO.Path]::GetFullPath($Executable))
$store = $assembly.GetType('CodexUsageTray.BadgePositionStore', $true)
$flags = [Reflection.BindingFlags]'Public,Static'
$load = $store.GetMethod('Load', $flags)
$save = $store.GetMethod('Save', $flags)
$remove = $store.GetMethod('Remove', $flags)
$loadLimit = $store.GetMethod('LoadLimit', $flags)
$saveLimit = $store.GetMethod('SaveLimit', $flags)
$first = 'test-' + [Guid]::NewGuid().ToString('N')
$second = 'test-' + [Guid]::NewGuid().ToString('N')

try {
    $badgeType = $assembly.GetType('CodexUsageTray.UsageBadgeForm', $true)
    $modeType = $assembly.GetType('CodexUsageTray.BadgeServices', $true)
    $badge = [Activator]::CreateInstance($badgeType, @([Windows.Forms.ContextMenuStrip]::new(), $first))
    try {
        if ($badge.Width -ne 168 -or $badge.Services.ToString() -ne 'Both') { throw 'Incorrect default' }
        if ($badge.ScalePercent -ne 100 -or $badge.Height -ne 42) { throw 'Incorrect default scale' }
        foreach ($percent in $badgeType::ScaleOptions) {
            $badge.SetScalePercent($percent)
            $column = [Math]::Round(84 * $percent / 100, [MidpointRounding]::AwayFromZero)
            $height = [Math]::Round(42 * $percent / 100, [MidpointRounding]::AwayFromZero)
            if ($badge.Width -ne 2 * $column -or $badge.Height -ne $height -or
                $store::LoadScale($first) -ne $percent -or $store::LoadScale($second) -ne 100) {
                throw "Incorrect scale or persistence at $percent%"
            }
            $badge.SetServices('Claude')
            if ($badge.Width -ne $column -or $badge.Height -ne $height) { throw 'Incorrect single width' }
            $badge.SetServices('Both')
        }
        $badge.SetScalePercent(100)
        foreach ($mode in @('Codex','Claude','Both')) {
            $badge.SetServices([Enum]::Parse($modeType, $mode))
            $expectedWidth = if ($mode -eq 'Both') { 168 } else { 84 }
            if ($badge.Width -ne $expectedWidth -or $store::LoadServices($first).ToString() -ne $mode -or
                $store::LoadServices($second).ToString() -ne 'Both') { throw "Service selection failed: $mode" }
        }
    } finally { $badge.Dispose() }
    $save.Invoke($null, @($first, [Drawing.Point]::new(100, 200)))
    $save.Invoke($null, @($second, [Drawing.Point]::new(300, 400)))
    $position1 = $load.Invoke($null, @($first))
    $position2 = $load.Invoke($null, @($second))
    if ($position1.X -ne 100 -or $position1.Y -ne 200 -or $position2.X -ne 300 -or $position2.Y -ne 400) {
        throw 'Per-monitor positions did not round-trip independently.'
    }
    $remove.Invoke($null, @($first))
    if ($null -ne $load.Invoke($null, @($first)) -or $null -eq $load.Invoke($null, @($second))) {
        throw 'Removing one position affected another position.'
    }
    $saveLimit.Invoke($null, @($first, 300))
    $saveLimit.Invoke($null, @($second, 10080))
    if ($loadLimit.Invoke($null, @($first)) -ne 300 -or $loadLimit.Invoke($null, @($second)) -ne 10080) {
        throw 'Per-monitor limit choices did not round-trip independently.'
    }

    $windowType = $assembly.GetType('CodexUsageTray.RateWindow', $true)
    $listType = [Collections.Generic.List``1].MakeGenericType($windowType)
    $windows = [Activator]::CreateInstance($listType)
    foreach ($duration in @(300, 10080)) {
        $window = [Activator]::CreateInstance($windowType, $true)
        $windowType.GetField('DurationMinutes').SetValue($window, [long]$duration)
        $windowType.GetField('UsedPercent').SetValue($window, $(if ($duration -eq 300) { 10 } else { 60 }))
        $windows.Add($window)
    }
    $select = $assembly.GetType('CodexUsageTray.UsageBadgeForm', $true).GetMethod('SelectWindow', $flags)
    foreach ($duration in @(300, 10080)) {
        $selected = $select.Invoke($null, @($windows, $duration))
        if ($windowType.GetField('DurationMinutes').GetValue($selected) -ne $duration) {
            throw 'Selected the wrong limit window.'
        }
    }
    $windows.RemoveAt(0)
    if ($null -ne $select.Invoke($null, @($windows, 300))) {
        throw 'A missing 5-hour limit should not use the weekly value.'
    }
    $nudge = $assembly.GetType('CodexUsageTray.UsageBadgeForm', $true).GetMethod('NudgePosition', $flags)
    $origin = [Drawing.Point]::new(5, 5)
    $maximum = [Drawing.Size]::new(10, 10)
    foreach ($case in @(
        @{ Key = [Windows.Forms.Keys]::Left; X = 4; Y = 5 },
        @{ Key = [Windows.Forms.Keys]::Right; X = 6; Y = 5 },
        @{ Key = [Windows.Forms.Keys]::Up; X = 5; Y = 4 },
        @{ Key = [Windows.Forms.Keys]::Down; X = 5; Y = 6 }
    )) {
        $result = $nudge.Invoke($null, @($origin, $case.Key, $maximum))
        if ($result.X -ne $case.X -or $result.Y -ne $case.Y) { throw "Wrong direction for $($case.Key)." }
    }
    $edge = $nudge.Invoke($null, @([Drawing.Point]::new(0, 0), [Windows.Forms.Keys]::Left, $maximum))
    if ($edge.X -ne 0 -or $edge.Y -ne 0) { throw 'Position crossed the screen edge.' }
    $dialogType = $assembly.GetType('CodexUsageTray.PositionDialog', $true)
    $dialog = [Activator]::CreateInstance($dialogType, $true)
    try {
        $script:receivedKey = [Windows.Forms.Keys]::None
        $dialogType.GetField('Nudge').SetValue($dialog, [Action[Windows.Forms.Keys]]{ param($key) $script:receivedKey = $key })
        $method = $dialogType.GetMethod('ProcessCmdKey', [Reflection.BindingFlags]'Instance,NonPublic')
        $message = [Windows.Forms.Message]::new()
        if (-not $method.Invoke($dialog, @($message, [Windows.Forms.Keys]::Left)) -or
            $script:receivedKey -ne [Windows.Forms.Keys]::Left) {
            throw 'The coordinate dialog did not handle the arrow key.'
        }
    }
    finally { $dialog.Dispose() }
    $form = New-Object Windows.Forms.Form
    try {
        $form.StartPosition = [Windows.Forms.FormStartPosition]::Manual
        $form.Location = [Drawing.Point]::new(100, 100)
        $form.Size = [Drawing.Size]::new(168, 42)
        $handle = $form.Handle
        $before = New-Object PositionTestNative+Rect
        $after = New-Object PositionTestNative+Rect
        [void][PositionTestNative]::GetWindowRect($handle, [ref]$before)
        $assembly.GetType('CodexUsageTray.NativeWindowPosition', $true).GetMethod('KeepOnTop', $flags).Invoke($null, @($handle))
        [void][PositionTestNative]::GetWindowRect($handle, [ref]$after)
        if ($before.Left -ne $after.Left -or $before.Top -ne $after.Top -or
            $before.Right -ne $after.Right -or $before.Bottom -ne $after.Bottom -or
            [PositionTestNative]::IsWindowVisible($handle)) {
            throw 'Restoring the window order changed the position, size, or visibility.'
        }
    }
    finally { $form.Dispose() }
    Write-Host 'Position storage smoke test passed.'
}
finally {
    $remove.Invoke($null, @($first))
    $remove.Invoke($null, @($second))
    $scaleKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\CodexUsageTray\BadgeScale', $true)
    if ($scaleKey) {
        $scaleKey.DeleteValue($first, $false)
        $scaleKey.Dispose()
    }
    $servicesKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\CodexUsageTray\BadgeServices', $true)
    if ($servicesKey) {
        $servicesKey.DeleteValue($first, $false)
        $servicesKey.Dispose()
    }
    $limitKey = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\CodexUsageTray\BadgeLimits', $true)
    if ($limitKey) {
        $limitKey.DeleteValue($first, $false)
        $limitKey.DeleteValue($second, $false)
        $limitKey.Dispose()
    }
}
