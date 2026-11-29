# Times launching and closing the real main window of an unpackaged build.
# Each run uses its own data folder and skips the single-instance lock, so a
# copy someone is already using is never activated, changed, or closed.
param(
    [Parameter(Mandatory)] [string] $ExecutablePath,
    [string] $Label = 'current',
    [ValidateRange(1, 50)] [int] $Runs = 10,
    # Wait between the window appearing and the close request. 0 closes during startup work.
    [ValidateRange(0, 60000)] [int] $SettleMilliseconds = 1500,
    # Count abnormal exits instead of failing, to compare against an older build that has them.
    [switch] $AllowAbnormalExit
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$out = Join-Path $root ('artifacts/performance/launch-close/' + $Label + '-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $out -Force | Out-Null
if (-not ('CleanupLaunchTimer' -as [type])) {
    Add-Type @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
public static class CleanupLaunchTimer {
    delegate bool EnumProc(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc callback, IntPtr state);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    static bool Shown(IntPtr window) {
        int cloaked;
        return IsWindowVisible(window) && (DwmGetWindowAttribute(window, 14, out cloaked, 4) != 0 || cloaked == 0);
    }
    static IntPtr FindWindow(int processId) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((window, state) => {
            uint owner;
            GetWindowThreadProcessId(window, out owner);
            if (owner != processId || !Shown(window)) return true;
            var title = new StringBuilder(64);
            GetWindowText(window, title, title.Capacity);
            if (title.ToString() != "cleanup") return true;
            found = window;
            return false;
        }, IntPtr.Zero);
        return found;
    }
    // Milliseconds: window shown, window gone after the close request, process ended after it, and exit code.
    public static double[] Measure(string exe, string arguments, int settle, int timeout) {
        var clock = Stopwatch.StartNew();
        using (var process = Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false })) {
            try {
                IntPtr window = IntPtr.Zero;
                while (window == IntPtr.Zero) {
                    if (process.HasExited) throw new Exception("Cleanup exited before showing its window (" + process.ExitCode + ").");
                    if (clock.ElapsedMilliseconds > timeout) throw new Exception("The main window did not appear.");
                    window = FindWindow(process.Id);
                    if (window == IntPtr.Zero) Thread.Sleep(2);
                }
                double shown = clock.Elapsed.TotalMilliseconds;
                Thread.Sleep(settle);
                var closing = Stopwatch.StartNew();
                if (!PostMessage(window, 0x0010, IntPtr.Zero, IntPtr.Zero)) throw new Exception("The close request failed.");
                double gone = -1;
                while (!process.WaitForExit(1)) {
                    if (gone < 0 && !Shown(window)) gone = closing.Elapsed.TotalMilliseconds;
                    if (closing.ElapsedMilliseconds > timeout) throw new Exception("Cleanup did not exit after its window was closed.");
                }
                double ended = closing.Elapsed.TotalMilliseconds;
                return new[] { shown, gone < 0 ? ended : gone, ended, (double)process.ExitCode };
            } finally {
                if (!process.HasExited) process.Kill();
            }
        }
    }
}
'@
}
function Get-Median([double[]] $Values) {
    $sorted = @($Values | Sort-Object)
    $middle = [math]::Floor($sorted.Count / 2)
    if ($sorted.Count % 2) { $sorted[$middle] } else { ($sorted[$middle - 1] + $sorted[$middle]) / 2 }
}
$profileRoot = Join-Path $out 'profile'
$report = Join-Path $profileRoot 'Cleanup/performance-audit.json'
$arguments = '--performance-audit --local-app-data-root "' + $profileRoot + '"'
# The first run extracts the portable build and fills the disk cache, so it is reported separately.
$results = for ($run = 0; $run -le $Runs; $run++) {
    Remove-Item -LiteralPath $report -ErrorAction SilentlyContinue
    $times = [CleanupLaunchTimer]::Measure($exe, $arguments, $SettleMilliseconds, 60000)
    $audit = if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report -Raw | ConvertFrom-Json }
    if (Test-Path -LiteralPath (Join-Path $profileRoot 'Cleanup/last-error.txt')) { throw "Cleanup reported an error. See $profileRoot." }
    [pscustomobject]@{
        run = $run
        windowShownMs = [math]::Round($times[0], 1)
        pageLoadedMs = if ($audit) { [math]::Round($audit.WindowLoadedMs, 1) }
        firstFrameMs = if ($audit) { [math]::Round($audit.FirstFrameMs, 1) }
        windowGoneMs = [math]::Round($times[1], 1)
        processEndedMs = [math]::Round($times[2], 1)
        exitCode = [int] $times[3]
        privateMiB = if ($audit) { [math]::Round($audit.PrivateMiB, 1) }
    }
}
$results | ConvertTo-Json | Set-Content (Join-Path $out 'results.json')
$results | Format-Table | Out-String -Width 160 | Write-Output
$crashed = @($results | Where-Object exitCode -ne 0)
if ($crashed.Count -and -not $AllowAbnormalExit) { throw "Cleanup exited with an error on $($crashed.Count) of $(@($results).Count) closes. Results: $out" }
$warm = @($results | Where-Object run -gt 0)
$summary = [ordered]@{ label = $Label; runs = $warm.Count; settleMs = $SettleMilliseconds; abnormalExits = $crashed.Count; closes = @($results).Count; firstRunWindowShownMs = $results[0].windowShownMs }
foreach ($metric in 'windowShownMs', 'pageLoadedMs', 'firstFrameMs', 'windowGoneMs', 'processEndedMs') {
    $values = @($warm.$metric | Where-Object { $null -ne $_ })
    if ($values.Count) { $summary[$metric] = [math]::Round((Get-Median $values), 1) }
}
[pscustomobject] $summary | ConvertTo-Json | Tee-Object (Join-Path $out 'summary.json')
Write-Output "Warm medians of $($warm.Count) runs. Results: $out"
