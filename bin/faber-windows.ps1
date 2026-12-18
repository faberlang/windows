# faber-windows.ps1 — Zero-boilerplate Windows build & watch tool for Faber Wasm apps.
#
# Usage:
#   faber-windows.ps1 build [-Entry src\main.fab] [-Out dist] [-LibraryHome ..]
#   faber-windows.ps1 check [-Entry src\main.fab] [-LibraryHome ..]
#   faber-windows.ps1 watch [-Entry src\main.fab] [-Out dist] [-LibraryHome ..]

param(
    [Parameter(Position = 0)]
    [ValidateSet("build", "check", "watch")]
    [string]$Command = "build",
    [string]$Entry = "src\main.fab",
    [string]$Out = "dist",
    [string]$LibraryHome = $(if ($env:LIBRARY_HOME) { $env:LIBRARY_HOME } else { (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path }),
    [string]$Faber = $(if ($env:FABER) { $env:FABER } else { "faber" })
)

$ErrorActionPreference = "Stop"

function Invoke-FaberBuild {
    New-Item -ItemType Directory -Path $Out -Force | Out-Null
    $wasmOut = Join-Path $Out "app.wasm"
    $wasmTmp = Join-Path $Out ".app.wasm.tmp"
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $Faber emit -t wasm --library-home $LibraryHome -o $wasmTmp $Entry
    if ($LASTEXITCODE -ne 0) {
        if (Test-Path $wasmTmp) { Remove-Item -Force $wasmTmp }
        throw "faber emit -t wasm failed with exit code $LASTEXITCODE"
    }
    Move-Item -Force $wasmTmp $wasmOut
    $sw.Stop()
    $size = (Get-Item $wasmOut).Length
    Write-Host "faber-windows: built $wasmOut ($size bytes) in $($sw.ElapsedMilliseconds) ms"
}

switch ($Command) {
    "check" {
        & $Faber check --library-home $LibraryHome $Entry
        exit $LASTEXITCODE
    }
    "build" {
        Invoke-FaberBuild
    }
    "watch" {
        Invoke-FaberBuild
        $srcDir = Split-Path -Parent (Resolve-Path $Entry)
        Write-Host "faber-windows: watching $srcDir for *.fab changes (Ctrl+C to stop)..."
        $watcher = New-Object System.IO.FileSystemWatcher $srcDir, "*.fab"
        $watcher.IncludeSubdirectories = $true
        $watcher.EnableRaisingEvents = $true
        $changeTypes = [System.IO.WatcherChangeTypes]::Changed -bor [System.IO.WatcherChangeTypes]::Created -bor [System.IO.WatcherChangeTypes]::Renamed
        while ($true) {
            $change = $watcher.WaitForChanged($changeTypes, 1000)
            if (-not $change.TimedOut) {
                try { Invoke-FaberBuild } catch { Write-Warning $_.Exception.Message }
            }
        }
    }
}
