# Walks the welcome tour in an isolated test copy: every step, Back, the keyboard, and finishing.
# Saves a screenshot of each step and checks that finishing records the tour as completed.
# The test copy can't change files or apps, and other open copies of cleanup are never touched.
# -ReducedMotion turns Windows animation effects off for the run and restores them afterwards.
# The window is kept on top so it is never covered (Windows stops drawing covered windows), and keyboard
# focus is handed back to the window that had it, so typing elsewhere can't move the tour along.
param(
    [Parameter(Mandatory)] [string] $ExecutablePath,
    [switch] $ReducedMotion
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ui-automation.ps1')
if (-not ('CleanupOnboardingNative' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CleanupOnboardingNative {
    [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, ref int value, uint flags);
    [DllImport("user32.dll")] public static extern bool SystemParametersInfo(uint action, uint param, IntPtr value, uint flags);
    [DllImport("user32.dll")] public static extern void keybd_event(byte key, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
}
'@
}
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$run = Join-Path (Split-Path $PSScriptRoot -Parent) ('artifacts/onboarding/' + [guid]::NewGuid().ToString('N'))
$profileRoot = Join-Path $run 'profile'
New-Item -ItemType Directory -Path $run -Force | Out-Null

function Get-Step {
    $progress = Find-CleanupUi -Name 'Step *' -Id 'OnboardingProgress' | Select-Object -First 1
    if (-not $progress) { return $null }
    if ($progress.Current.Name -notmatch '^Step (\d+) of (\d+)$') { throw "Unexpected progress name: $($progress.Current.Name)" }
    [pscustomobject]@{ Index = [int]$Matches[1]; Count = [int]$Matches[2] }
}
function Wait-Step([int] $Index) {
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    do {
        $step = Get-Step
        if ($step -and $step.Index -eq $Index) { return $step }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The tour did not reach step $Index (at $($step.Index))."
}
# Waits for the tour to leave the window; saves a screenshot when it doesn't.
function Wait-TourClosed([string] $Failure) {
    # Full-tree UI Automation queries run on the app's UI thread, so poll gently and let the fade finish first.
    Start-Sleep -Milliseconds 600
    $deadline = [DateTime]::UtcNow.AddSeconds(5)
    while ((Find-CleanupUi -Name '*' -Id 'OnboardingOverlay') -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 250 }
    if (Find-CleanupUi -Name '*' -Id 'OnboardingOverlay') {
        $stuck = Join-Path $run 'stuck.png'
        Save-CleanupUiScreenshot $stuck
        throw "$Failure Window at that moment: $stuck"
    }
}
# Keys go to the foreground window only, so they are sent only when Windows lets cleanup come forward.
function Send-Key([byte] $Key) {
    [CleanupUiNative]::SetForegroundWindow($script:UiProcess.MainWindowHandle) | Out-Null
    Start-Sleep -Milliseconds 150
    if ([CleanupUiNative]::GetForegroundWindow() -ne $script:UiProcess.MainWindowHandle) { return $false }
    [CleanupOnboardingNative]::keybd_event($Key, 0, 0, [UIntPtr]::Zero)
    [CleanupOnboardingNative]::keybd_event($Key, 0, 2, [UIntPtr]::Zero)
    return $true
}

$getAnimations = 0x1042; $setAnimations = 0x1043
$originalAnimations = 0
if (-not [CleanupOnboardingNative]::SystemParametersInfo($getAnimations, 0, [ref]$originalAnimations, 0)) { throw 'Could not read the Windows animation setting.' }
if ($ReducedMotion -and -not [CleanupOnboardingNative]::SystemParametersInfo($setAnimations, 0, [IntPtr]0, 2)) { throw 'Could not turn Windows animations off.' }
$process = $null
# The new window takes keyboard focus when it opens; it is handed back so typing elsewhere can't move the tour.
$previousForeground = [CleanupUiNative]::GetForegroundWindow()
try {
    $process = Start-Process -FilePath $exe -ArgumentList @('--performance-audit', '--local-app-data-root', ('"' + $profileRoot + '"'), '--show-onboarding') -PassThru
    $startup = [Diagnostics.Stopwatch]::StartNew()
    while ($process.MainWindowHandle -eq 0) {
        if ($process.HasExited) { throw "cleanup exited before showing its window ($($process.ExitCode))." }
        if ($startup.Elapsed.TotalSeconds -gt 30) { throw 'The main window did not appear.' }
        Start-Sleep -Milliseconds 50
        $process.Refresh()
    }
    # Topmost without moving, resizing, or activating it (HWND_TOPMOST; SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE).
    [void][CleanupOnboardingNative]::SetWindowPos($process.MainWindowHandle, [IntPtr]::new(-1), 0, 0, 0, 0, 0x0013)
    Start-Sleep -Milliseconds 300
    [void][CleanupUiNative]::SetForegroundWindow($previousForeground)
    Connect-CleanupUi $process.Id
    $first = Wait-Step 1
    $count = $first.Count
    if (-not (Find-CleanupUi -Name 'Welcome tour' -Id 'OnboardingOverlay')) { throw 'The tour is not exposed to screen readers as "Welcome tour".' }
    if (Find-CleanupUi -Name '*' -Type 'Button' -Id 'OnboardingBack') { throw 'Back is shown on the first step.' }

    $shots = @()
    for ($index = 1; $index -le $count; $index++) {
        Wait-Step $index | Out-Null
        Start-Sleep -Milliseconds 1200   # Let the step's entrance settle before capturing.
        $shot = Join-Path $run ('step-{0}.png' -f $index)
        Save-CleanupUiScreenshot $shot
        $shots += $shot
        if ($index -lt $count) { Invoke-CleanupUi 'Next step' 'OnboardingNext' }
    }
    if (-not (Find-CleanupUi -Name 'Finish tour' -Type 'Button' -Id 'OnboardingNext')) { throw 'The last step does not offer "Finish tour".' }

    Invoke-CleanupUi 'Previous step' 'OnboardingBack'
    Wait-Step ($count - 1) | Out-Null
    # Right, Left, Right: each must move exactly one step.
    $keyboard = 'arrow keys'
    foreach ($press in @(@(0x27, $count), @(0x25, ($count - 1)), @(0x27, $count))) {
        if (-not (Send-Key $press[0])) { $keyboard = 'arrow keys skipped (cleanup could not stay in the foreground)'; break }
        Wait-Step $press[1] | Out-Null
    }
    [void][CleanupUiNative]::SetForegroundWindow($previousForeground)
    if ((Get-Step).Index -ne $count) { Invoke-CleanupUi 'Next step' 'OnboardingNext' }
    Wait-Step $count | Out-Null

    Invoke-CleanupUi 'Finish tour' 'OnboardingNext'
    Wait-TourClosed 'The tour did not close after finishing.'
    $settings = Get-ChildItem -LiteralPath $profileRoot -Recurse -Filter 'settings.json' | Select-Object -First 1
    if (-not $settings -or -not (Get-Content -LiteralPath $settings.FullName -Raw | ConvertFrom-Json).onboardingCompleted) { throw 'Finishing the tour did not record it as completed.' }
    $after = Join-Path $run 'after.png'
    Save-CleanupUiScreenshot $after

    # Settings replays the tour, and Skip closes it.
    Select-CleanupUi Settings
    Invoke-CleanupUi 'Show the welcome tour again'
    Wait-Step 1 | Out-Null
    Invoke-CleanupUi 'Skip tour' 'OnboardingSkip'
    Wait-TourClosed 'Skip did not close the tour replayed from Settings.'
    if (Get-ChildItem -LiteralPath $profileRoot -Recurse -Filter 'last-error.txt') { throw 'cleanup reported an unhandled error during the tour.' }

    $mode = if ($ReducedMotion) { 'animations off' } else { 'animations on' }
    Write-Output "Passed ($mode): $count steps, Back, $keyboard, finish, completion saved, replay from Settings, Skip."
    $shots + $after | ForEach-Object { Write-Output "Screenshot: $_" }
} catch {
    $failure = Get-ChildItem -LiteralPath $profileRoot -Recurse -Filter 'last-error.txt' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($failure) { throw "cleanup reported an unhandled error during the tour:`n$(Get-Content -LiteralPath $failure.FullName -Raw)" }
    throw
} finally {
    if ($ReducedMotion) { [void][CleanupOnboardingNative]::SystemParametersInfo($setAnimations, 0, [IntPtr]$originalAnimations, 2) }
    if ($process -and -not $process.HasExited) {
        [void]$process.CloseMainWindow()
        if (-not $process.WaitForExit(10000)) { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue }
    }
}
