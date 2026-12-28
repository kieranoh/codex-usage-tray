param([string]$Executable = (Join-Path $PSScriptRoot '..\dist\CodexUsageTray.exe'), [switch]$Live)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$assembly = [Reflection.Assembly]::LoadFile([IO.Path]::GetFullPath($Executable))
$reader = $assembly.GetType('CodexUsageTray.ClaudeLimits')
$badge = $assembly.GetType('CodexUsageTray.UsageBadgeForm')
$windows = @{
    five_hour = @{ utilization = 12; resets_at = [DateTimeOffset]::UtcNow.AddHours(1).ToString('o') }
    seven_day = @{ utilization = 76; resets_at = [DateTimeOffset]::UtcNow.AddDays(2).ToString('o') }
}
function Get-TestLimits {
    $payload = @{ response = @{ request_id = 'tray'; subtype = 'success'; response = @{rate_limits = $windows} } }
    return ,$reader::Parse("{}`n" + ($payload | ConvertTo-Json -Depth 8 -Compress))
}
$limits = Get-TestLimits
if ($limits.Count -ne 2 -or $badge::SelectWindow($limits,300).RemainingPercent -ne 88 -or
    $badge::SelectWindow($limits,10080).RemainingPercent -ne 24 -or
    $badge::SelectWindow($limits,0).RemainingPercent -ne 24) { throw 'Incorrect limits' }
$windows.seven_day.resets_at = '2020-01-01T00:00:00+00:00'
if ((Get-TestLimits).Count -ne 1) { throw 'Expired window accepted' }
$windows.five_hour = @{ utilization = 0; resets_at = $null }
if ((Get-TestLimits)[0].RemainingPercent -ne 100) { throw 'Unused window missing' }
if ($reader::Parse('{}').Count -ne 0) { throw 'Missing data accepted' }
if ($Live) {
    $actual = $reader::Fetch()
    if ($actual.Count -eq 0) { throw 'No Claude limits returned' }
    $actual | Format-Table Label,RemainingPercent,ResetsAt
}
Write-Output 'Claude smoke test passed.'
