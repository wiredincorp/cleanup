# Closes the real main window while a folder scan or the app list is still loading, and
# checks that cleanup exits normally. UI work left running during close used to end the
# process with a stowed exception (0xC000027B) after the window had already gone.
# Runs an isolated test copy off-screen. It can't change files or apps, and other open
# copies of cleanup are never touched.
param(
    [Parameter(Mandatory)] [string] $ExecutablePath,
    [ValidateRange(1, 100)] [int] $Runs = 10,
    [ValidateSet('Disk analyzer', 'Applications')] [string[]] $Pages = @('Disk analyzer', 'Applications'),
    [ValidateRange(100, 30000)] [int] $CloseLimitMilliseconds = 3000
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ui-automation.ps1')
if (-not ('CleanupCloseNative' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class CleanupCloseNative {
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
}
'@
}
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$out = Join-Path (Split-Path $PSScriptRoot -Parent) ('artifacts/close-check/' + [guid]::NewGuid().ToString('N'))
$results = foreach ($page in $Pages) {
    for ($run = 1; $run -le $Runs; $run++) {
        $profileRoot = Join-Path $out "$page-$run"
        $process = Start-Process -FilePath $exe -ArgumentList @('--performance-audit', '--local-app-data-root', ('"' + $profileRoot + '"')) -PassThru
        try {
            $startup = [Diagnostics.Stopwatch]::StartNew()
            while ($process.MainWindowHandle -eq 0) {
                if ($process.HasExited) { throw "cleanup exited before showing its window ($($process.ExitCode))." }
                if ($startup.Elapsed.TotalSeconds -gt 30) { throw 'The main window did not appear.' }
                Start-Sleep -Milliseconds 25
                $process.Refresh()
            }
            $window = $process.MainWindowHandle
            # Move off-screen without resizing, reordering, or activating, so nobody can click in it.
            [void][CleanupCloseNative]::SetWindowPos($window, [IntPtr]::Zero, -6000, 200, 0, 0, 0x0015)
            Start-Sleep -Milliseconds 800
            # Attach to exactly the process started above.
            $script:UiProcess = $process
            $script:UiWindow = [System.Windows.Automation.AutomationElement]::FromHandle($window)
            if (-not (Find-CleanupUi 'cleanup (test copy)' 'Text')) { throw 'This build does not protect its test copy; refusing to continue.' }
            Select-CleanupUi $page
            # Vary the delay so closing lands at different points of the background work.
            Start-Sleep -Milliseconds $(if ($page -eq 'Disk analyzer') { 1500 + 300 * ($run % 10) } else { 100 + 150 * ($run % 10) })
            $closing = [Diagnostics.Stopwatch]::StartNew()
            if (-not [CleanupUiNative]::PostMessage($window, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero)) { throw 'The close request failed.' }
            $gone = -1
            while (-not $process.WaitForExit(1)) {
                if ($gone -lt 0 -and -not [CleanupCloseNative]::IsWindowVisible($window)) { $gone = $closing.ElapsedMilliseconds }
                if ($closing.Elapsed.TotalSeconds -gt 30) { throw 'cleanup did not exit after its window was closed.' }
            }
            [pscustomobject]@{
                page = $page
                run = $run
                windowGoneMs = if ($gone -lt 0) { $closing.ElapsedMilliseconds } else { $gone }
                processEndedMs = $closing.ElapsedMilliseconds
                exitCode = $process.ExitCode
                reportedError = Test-Path -LiteralPath (Join-Path $profileRoot 'Cleanup/last-error.txt')
            }
        } finally {
            if (-not $process.HasExited) { $process.Kill(); [void]$process.WaitForExit(5000) }
        }
    }
}
$results | ConvertTo-Json | Set-Content (Join-Path $out 'results.json')
foreach ($group in $results | Group-Object page) {
    $bad = @($group.Group | Where-Object { $_.exitCode -ne 0 -or $_.reportedError }).Count
    $slowest = ($group.Group.processEndedMs | Measure-Object -Maximum).Maximum
    $slowestGone = ($group.Group.windowGoneMs | Measure-Object -Maximum).Maximum
    Write-Output ("{0}: {1} closes, {2} crashed, window gone within {3} ms, process ended within {4} ms" -f $group.Name, $group.Count, $bad, $slowestGone, $slowest)
}
$failed = @($results | Where-Object { $_.exitCode -ne 0 -or $_.reportedError })
if ($failed.Count) { throw "cleanup crashed on $($failed.Count) of $(@($results).Count) closes. Results: $out" }
if (@($results | Where-Object processEndedMs -gt $CloseLimitMilliseconds).Count) { throw "cleanup took longer than $CloseLimitMilliseconds ms to close. Results: $out" }
Write-Output "Passed: closing during background work exits normally. Results: $out"
