param([string]$Executable = (Join-Path $PSScriptRoot '..\dist\CodexUsageTray.exe'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
$assembly = [Reflection.Assembly]::LoadFile([IO.Path]::GetFullPath($Executable))
$type = $assembly.GetType('CodexUsageTray.UsageMenu')
$menu = [Activator]::CreateInstance($type)
$click = $type.GetMethod('CloseIfOutside',[Reflection.BindingFlags]'Instance,NonPublic')
try {
    $item = $menu.Items.Add('Limits')
    [void]$item.DropDownItems.Add('5h')
    [void]$menu.Items.Add('Refresh')
    $menu.Show([Drawing.Point]::new(100,100))
    $item.ShowDropDown()
    [Windows.Forms.Application]::DoEvents()
    if (!$item.DropDown.Visible) { throw 'Submenu not visible' }
    foreach ($bounds in @($menu.Bounds, $item.DropDown.Bounds)) {
        $click.Invoke($menu, @([Drawing.Point]::new(($bounds.X+5),($bounds.Y+5))))
        if (!$menu.Visible) { throw 'Inside click dismissed menu' }
    }
    $click.Invoke($menu, @([Drawing.Point]::new(0,0)))
    if ($menu.Visible -or $item.DropDown.Visible) { throw 'Outside click failed' }
    Write-Output 'Menu smoke test passed.'
} finally {
    $menu.Dispose()
}
