# Updates an older portable Cleanup.exe from the real GitHub releases, the way a person would: click the sidebar
# logo, wait for "Restart to update", click again, and check the newer version reopens from the same file.
# Runs a copy in artifacts/self-update as an isolated test copy, so no real profile, app or file is touched.
# -ExecutablePath must be a portable build older than the newest release, for example:
#   scripts/package-desktop.ps1 -Version 0.1.7 -ReleaseTag v0.1.7-rc.9
param(
    [Parameter(Mandatory)] [string] $ExecutablePath,
    [int] $DownloadTimeoutSeconds = 600
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ui-automation.ps1')
$source = (Resolve-Path -LiteralPath $ExecutablePath).Path
$run = Join-Path (Split-Path $PSScriptRoot -Parent) ('artifacts/self-update/' + [guid]::NewGuid().ToString('N'))
$app = Join-Path $run 'app'
$profileRoot = Join-Path $run 'profile'
New-Item -ItemType Directory -Path $app, $profileRoot -Force | Out-Null
$exe = Join-Path $app 'Cleanup.exe'
Copy-Item -LiteralPath $source -Destination $exe
$before = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
$arguments = @('--performance-audit', '--local-app-data-root', ('"' + $profileRoot + '"'), '--no-onboarding', '--allow-self-update')

function Wait-Window([System.Diagnostics.Process] $Process) {
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    while ($Process.MainWindowHandle -eq 0) {
        if ($Process.HasExited) { throw "cleanup exited before showing its window ($($Process.ExitCode))." }
        if ([DateTime]::UtcNow -gt $deadline) { throw 'The main window did not appear.' }
        Start-Sleep -Milliseconds 200
        $Process.Refresh()
    }
}
# One element by automation ID, without walking the whole tree on every poll.
function Get-Brand {
    $condition = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'BrandButton')
    $script:UiWindow.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}
function Invoke-Brand {
    (Get-Brand).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

$process = $null
$updated = $null
try {
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -PassThru
    Wait-Window $process
    Connect-CleanupUi $process.Id
    Start-Sleep -Seconds 2
    if (-not (Get-Brand)) { throw 'The sidebar logo button is missing.' }
    Invoke-Brand

    $deadline = [DateTime]::UtcNow.AddSeconds($DownloadTimeoutSeconds)
    $seen = @()
    do {
        Start-Sleep -Seconds 1
        $name = (Get-Brand).Current.Name
        if ($seen[-1] -ne $name -and $name -notmatch '^Downloading .* \d') { $seen += $name }
        if ($name -like 'Update failed*') { throw "The update failed: $name" }
        if ($name -like '*available*') { throw "This copy offered the release page instead of updating itself: $name" }
        if ($name -like 'Up to date*') { throw "Nothing newer than $before was found; use an older build." }
    } until ($name -like 'Restart to update*' -or [DateTime]::UtcNow -gt $deadline)
    if ($name -notlike 'Restart to update*') { throw "The update did not finish downloading in time (last: $name)." }
    if (-not (Find-CleanupUi -Name 'Restart to update*' -Type 'Button' -Id 'UpdateButton')) { throw 'The title bar does not offer "Restart to update".' }
    $download = Get-ChildItem -LiteralPath $profileRoot -Recurse -Filter 'Cleanup.exe' | Select-Object -First 1
    if (-not $download) { throw 'The downloaded update is not in the profile.' }
    $tag = Split-Path (Split-Path $download.FullName) -Leaf
    $expected = (Invoke-WebRequest -UseBasicParsing "https://github.com/wiredincorp/cleanup/releases/download/$tag/SHA256SUMS.txt").Content
    if ($expected -is [byte[]]) { $expected = [Text.Encoding]::UTF8.GetString($expected) }
    $published = ($expected -split "`n" | Where-Object { $_ -match '\s\*?Cleanup\.exe\s*$' } | Select-Object -First 1).Substring(0, 64).ToLowerInvariant()
    if ((Get-FileHash -LiteralPath $download.FullName -Algorithm SHA256).Hash.ToLowerInvariant() -ne $published) { throw 'The downloaded update does not match the published checksum.' }

    Invoke-Brand
    if (-not $process.WaitForExit(15000)) { throw 'The old version did not close to restart.' }
    $deadline = [DateTime]::UtcNow.AddSeconds(30)
    do {
        Start-Sleep -Milliseconds 500
        $updated = Get-Process Cleanup -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe } | Select-Object -First 1
    } until ($updated -or [DateTime]::UtcNow -gt $deadline)
    if (-not $updated) { throw 'The updated version did not start.' }
    Wait-Window $updated
    $after = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
    if ((Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash.ToLowerInvariant() -ne $published) { throw 'Cleanup.exe was not replaced by the update.' }
    if (-not (Get-ChildItem -LiteralPath $app -Filter 'Cleanup.exe*.old')) { throw 'The old version was not set aside.' }
    if (Get-ChildItem -LiteralPath $profileRoot -Recurse -Filter 'last-error.txt') { throw 'cleanup reported an unhandled error during the update.' }
    Write-Output "Passed: $before updated itself to $after ($tag) through the sidebar logo. Steps shown: $($seen -join ' -> ')."
} finally {
    foreach ($running in @($updated, $process)) {
        if ($running -and -not $running.HasExited) {
            [void]$running.CloseMainWindow()
            if (-not $running.WaitForExit(10000)) { Stop-Process -Id $running.Id -Force -ErrorAction SilentlyContinue }
        }
    }
}
