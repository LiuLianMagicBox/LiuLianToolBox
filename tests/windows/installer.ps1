param([Parameter(Mandatory)][string]$Installer)

$ErrorActionPreference = 'Stop'
$Installer = (Resolve-Path -LiteralPath $Installer).Path
$local = [Environment]::GetFolderPath('LocalApplicationData')
$appDir = Join-Path $local 'Programs\LiuLianToolBox'
$exe = Join-Path $appDir 'LiuLianToolBox.exe'
$profileDir = Join-Path $local 'LiuLianToolBox'
$settings = Join-Path $profileDir 'settings.json'
$menuLink = Join-Path ([Environment]::GetFolderPath('Programs')) 'LiuLianToolBox.lnk'
$startupLink = Join-Path ([Environment]::GetFolderPath('Startup')) 'LiuLianToolBox.lnk'
$registration = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\LiuLianMagicBox.LiuLianToolBox_is1'
$uninstaller = Join-Path $appDir 'unins000.exe'
$silent = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-')

function Require($condition, [string]$message) {
    if (-not $condition) { throw $message }
}
function Wait-For([string]$message, [scriptblock]$condition) {
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    while (-not (& $condition)) {
        if ([DateTime]::UtcNow -ge $deadline) { throw $message }
        Start-Sleep -Milliseconds 150
    }
}
function Run-Setup([string]$binary, [string[]]$options = @()) {
    $setup = Start-Process -FilePath $binary -ArgumentList ($silent + $options) -Wait -PassThru
    Require ($setup.ExitCode -eq 0) "Setup exited with code $($setup.ExitCode)."
}

# Only touch a fresh test account. Settings are deliberately retained by the uninstaller.
foreach ($path in @($appDir, $profileDir, $menuLink, $startupLink, $registration)) {
    Require (-not (Test-Path -LiteralPath $path)) "An existing installation or profile was found at $path."
}
Require (-not (Get-Process -Name LiuLianToolBox -ErrorAction SilentlyContinue)) 'ToolBox is already running.'

Add-Type -Namespace ToolBoxTest -Name Window -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
    uint flags, uint timeout, out IntPtr result);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool IsWindowVisible(IntPtr hWnd);
'@

$handoffLog = Join-Path $env:TEMP "ToolBox-handoff-$([guid]::NewGuid()).log"
$handoff = $null
try {
    Run-Setup $Installer
    Require ((Test-Path $exe) -and (Test-Path $menuLink) -and (Test-Path $registration)) 'Missing app, Start menu shortcut or uninstall entry.'
    Require (-not (Test-Path $startupLink)) 'The sign-in shortcut must be opt-in.'
    $shell = New-Object -ComObject WScript.Shell
    $menu = $shell.CreateShortcut($menuLink)
    Require (($menu.TargetPath -eq $exe) -and (-not $menu.Arguments)) 'Incorrect Start menu shortcut.'

    [IO.Directory]::CreateDirectory($profileDir) | Out-Null
    $alarm = @{ alarm = @{ id = 'offline'; due = [DateTimeOffset]::UtcNow.ToString('o') }; fired = $false }
    @{ name = 'Installer test PC'; endpoint = 'https://www.liulian.dev/toolbox'; alarms = @{ offline = $alarm } } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $settings -Encoding utf8NoBOM
    $before = (Get-FileHash $settings).Hash
    Run-Setup $Installer @('/TASKS=startup')
    Require (-not (Test-Path $menuLink)) 'Deselecting the Start menu task left its shortcut installed.'
    Require ((Get-FileHash $settings).Hash -eq $before) 'Reinstall changed the existing profile.'
    $startup = $shell.CreateShortcut($startupLink)
    Require (($startup.TargetPath -eq $exe) -and ($startup.Arguments -eq '--background')) 'Incorrect sign-in shortcut.'

    Start-Process -FilePath $startupLink
    Wait-For 'The saved alarm did not fire on a background start.' {
        (Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json).alarms.offline.fired
    }
    $primary = Get-Process -Name LiuLianToolBox
    Require ($primary.MainWindowHandle -eq [IntPtr]::Zero) 'Sign-in displayed the main window.'
    foreach ($opening in 1..2) {
        Start-Process -FilePath $exe
        Wait-For 'Launching ToolBox again did not restore the original window.' {
            $primary.Refresh()
            $primary.MainWindowHandle -ne [IntPtr]::Zero -and @(Get-Process -Name LiuLianToolBox).Count -eq 1
        }
        $window = $primary.MainWindowHandle
        # The title bar sends WM_SYSCOMMAND / SC_CLOSE. A direct WM_CLOSE requests task termination.
        $reply = [IntPtr]::Zero
        $sent = [ToolBoxTest.Window]::SendMessageTimeout($window, 0x112, [IntPtr]::new(0xF060), [IntPtr]::Zero, 2, 3000, [ref]$reply)
        Require ($sent -ne [IntPtr]::Zero) 'The title-bar close command did not reach the window.'
        Wait-For 'Closing the window did not leave ToolBox running in the tray.' {
            Require (-not $primary.HasExited) 'The process exited on title-bar close.'
            -not [ToolBoxTest.Window]::IsWindowVisible($window)
        }
    }

    # Start the updater while the old app still holds its mutex, then let the app exit.
    $before = (Get-FileHash $settings).Hash
    $handoff = Start-Process -FilePath $Installer -PassThru -ArgumentList ($silent + @(
        "/TOOLBOXUPDATEPID=$($primary.Id)", "/LOG=`"$handoffLog`""
    ))
    Wait-For 'Setup did not wait for the running ToolBox process.' {
        if ($handoff.HasExited) { throw "Setup exited before ToolBox with code $($handoff.ExitCode)." }
        (Test-Path -LiteralPath $handoffLog) -and
            (Select-String -LiteralPath $handoffLog -SimpleMatch -Quiet -Pattern "Waiting for ToolBox process $($primary.Id) to exit.")
    }

    # End only the test window's session, exercising the shutdown path while it is hidden.
    $reply = [IntPtr]::Zero
    $one = [IntPtr]::new(1)
    $sent = [ToolBoxTest.Window]::SendMessageTimeout($window, 0x11, [IntPtr]::Zero, $one, 2, 3000, [ref]$reply)
    Require ($sent -ne [IntPtr]::Zero -and $reply -ne [IntPtr]::Zero) 'ToolBox vetoed session shutdown.'
    [void][ToolBoxTest.Window]::SendMessageTimeout($window, 0x16, $one, $one, 2, 3000, [ref]$reply)
    Require ($primary.WaitForExit(10000)) 'The hidden process did not exit at session shutdown.'
    Require ($handoff.WaitForExit(30000)) 'Setup did not finish after ToolBox exited.'
    Require ($handoff.ExitCode -eq 0) "Update setup exited with code $($handoff.ExitCode)."
    Require ((Get-FileHash $settings).Hash -eq $before) 'Update changed the existing profile.'
    Require ((Test-Path $startupLink) -and (-not (Test-Path $menuLink))) 'Update did not retain the previous shortcut choices.'

    Run-Setup $Installer @('/TASKS=startmenu')
    Require (-not (Test-Path $startupLink)) 'Deselecting sign-in left its shortcut installed.'
    Require (Test-Path $menuLink) 'Selecting the Start menu task did not restore its shortcut.'
    Run-Setup $Installer @('/MERGETASKS=startup')
    Require ((Test-Path $menuLink) -and (Test-Path $startupLink)) 'The shortcut tasks could not be selected together.'
    Run-Setup $uninstaller
    foreach ($path in @($exe, $menuLink, $startupLink, $registration)) {
        Require (-not (Test-Path -LiteralPath $path)) "Uninstall left $path behind."
    }
    Require ((Get-FileHash $settings).Hash -eq $before) 'Uninstall changed the profile.'
    Write-Host 'Verified install, shortcut preferences, background alarm, close, reopen, update handoff, shutdown and uninstall.'
}
finally {
    Get-Process -Name LiuLianToolBox -ErrorAction SilentlyContinue |
        Where-Object Path -eq $exe | Stop-Process -Force
    if ($handoff -and -not $handoff.HasExited) { [void]$handoff.WaitForExit(30000) }
    if (Test-Path -LiteralPath $handoffLog) { Remove-Item -LiteralPath $handoffLog }
    if (Test-Path $uninstaller) { Run-Setup $uninstaller }
    if (Test-Path $settings) { Remove-Item -LiteralPath $settings }
    if (Test-Path $profileDir) { [IO.Directory]::Delete($profileDir) }
}
