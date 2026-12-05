# Installs or updates VR Performance Logger for the current user (no administrator rights needed).
#   -NoStart    install only
#   -Autostart  also start it at Windows logon, in the notification area (the same Run value as the installer and the
#               window's "start with Windows" checkbox)
param([switch]$NoStart, [switch]$Autostart)
$ErrorActionPreference = "Stop"
$built = Join-Path $PSScriptRoot "bin\VRPerformanceLogger.exe"
if (-not (Test-Path $built)) { $built = Join-Path $PSScriptRoot "VRPerformanceLogger.exe" }
if (-not (Test-Path $built)) { throw "VRPerformanceLogger.exe not found: run build.ps1 first" }
$dest = Join-Path $env:LOCALAPPDATA "Programs\VRPerformanceLogger"
New-Item -ItemType Directory -Force $dest | Out-Null

# Stop a running instance cleanly: it closes the current session and writes its summary first.
if (Get-Process VRPerformanceLogger -ErrorAction SilentlyContinue) {
    try {
        $ev = [System.Threading.EventWaitHandle]::OpenExisting("Local\VRPerformanceLogger.Stop")
        [void]$ev.Set()
        $ev.Dispose()
    } catch { }
    Get-Process VRPerformanceLogger -ErrorAction SilentlyContinue | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue
    Get-Process VRPerformanceLogger -ErrorAction SilentlyContinue | Stop-Process -Force
    Write-Host "stopped the running logger"
}

# The logger was called "VR Session Logger" before: stop that one the same way and remove its program and shortcuts.
# Its recorded sessions stay; the new logger moves them to its own data folder when it starts.
if (Get-Process VRSessionLogger -ErrorAction SilentlyContinue) {
    try { $ev = [System.Threading.EventWaitHandle]::OpenExisting("Local\VRSessionLogger.Stop"); [void]$ev.Set(); $ev.Dispose() } catch { }
    Get-Process VRSessionLogger -ErrorAction SilentlyContinue | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue
    Get-Process VRSessionLogger -ErrorAction SilentlyContinue | Stop-Process -Force
    Write-Host "stopped VR Session Logger (the previous name)"
}
$oldStartup = Test-Path (Join-Path ([Environment]::GetFolderPath("Startup")) "VR Session Logger.lnk")
foreach ($old in (Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\VR Session Logger.lnk"),
                 (Join-Path ([Environment]::GetFolderPath("Startup")) "VR Session Logger.lnk")) {
    if (Test-Path $old) { Remove-Item $old -Force }
}
$oldProgram = Join-Path $env:LOCALAPPDATA "Programs\VRSessionLogger"
if (Test-Path (Join-Path $oldProgram "VRSessionLogger.exe")) { Remove-Item $oldProgram -Recurse -Force; Write-Host "removed $oldProgram" }
if ($oldStartup) { $Autostart = $true }   # keep starting at logon if the old one did

$exe = Join-Path $dest "VRPerformanceLogger.exe"
if ((Resolve-Path $built).Path -ne $exe) { Copy-Item $built $exe -Force }
if (-not (Test-Path (Join-Path $dest "config.ini"))) { Copy-Item (Join-Path $PSScriptRoot "config.ini") $dest }
foreach ($f in "README.md", "LICENSE", "build.ps1", "install.ps1") {
    $from = Join-Path $PSScriptRoot $f
    if ((Test-Path $from) -and ((Resolve-Path $from).Path -ne (Join-Path $dest $f))) { Copy-Item $from $dest -Force }
}
$srcFrom = Join-Path $PSScriptRoot "src"
if ((Test-Path $srcFrom) -and ((Resolve-Path $srcFrom).Path -ne (Join-Path $dest "src"))) {
    New-Item -ItemType Directory -Force (Join-Path $dest "src") | Out-Null
    Copy-Item (Join-Path $srcFrom "*") (Join-Path $dest "src") -Recurse -Force
}

# Session viewer: the page (viewer) and its interface texts (locales) are served by the logger on demand.
foreach ($dir in "viewer", "locales") {
    $from = Join-Path $PSScriptRoot $dir
    if ((Test-Path $from) -and ((Resolve-Path $from).Path -ne (Join-Path $dest $dir))) {
        New-Item -ItemType Directory -Force (Join-Path $dest $dir) | Out-Null
        Copy-Item (Join-Path $from "*") (Join-Path $dest $dir) -Force
    }
}

$shell = New-Object -ComObject WScript.Shell
function New-Shortcut([string]$path) {
    $l = $shell.CreateShortcut($path)
    $l.TargetPath = $exe
    $l.WorkingDirectory = $dest
    $l.Description = "VR Performance Logger (VRPL): records PC VR sessions (SteamVR, the streamer, VRChat) for later analysis"
    $l.Save()
}
New-Shortcut (Join-Path $env:APPDATA "Microsoft\Windows\Start Menu\Programs\VR Performance Logger.lnk")
$startupLnk = Join-Path ([Environment]::GetFolderPath("Startup")) "VR Performance Logger.lnk"
if (Test-Path $startupLnk) { Remove-Item $startupLnk -Force; $Autostart = $true }   # older installs used a Startup shortcut
if ($Autostart) {
    Set-ItemProperty -Path "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "VRPerformanceLogger" -Value "`"$exe`" --background"
    Write-Host "autostart at logon enabled"
}
Write-Host "installed to $dest"

if (-not $NoStart) {
    # Launched through Explorer so it does not belong to the calling process tree (terminal, IDE, agent session):
    # closing or updating that program cannot take the logger down with it.
    Start-Process explorer.exe -ArgumentList "`"$exe`""
    Write-Host "started"
}
