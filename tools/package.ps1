# Builds the release files in dist\: the installer (Inno Setup 6) and a portable zip.
#   powershell -ExecutionPolicy Bypass -File tools\package.ps1 [-Iscc <path to ISCC.exe>] [-SkipBuild]
# -SkipBuild packages bin\VRPerformanceLogger.exe as it is (the release workflow signs it first).
# The version comes from Core.Version (src\Core.cs). NewLink bundles the files of the portable zip.
param([string]$Iscc, [switch]$SkipBuild)
$ErrorActionPreference = "Stop"
$repo = Split-Path $PSScriptRoot -Parent
if (-not $SkipBuild) { & (Join-Path $repo "build.ps1") | Out-Null }
$m = Select-String -Path (Join-Path $repo "src\Core.cs") -Pattern 'Version = "([0-9.]+)"' | Select-Object -First 1
if (-not $m) { throw "version not found in src\Core.cs" }
$version = $m.Matches[0].Groups[1].Value
$dist = Join-Path $repo "dist"
New-Item -ItemType Directory -Force $dist | Out-Null

# Portable zip: run VRPerformanceLogger.exe from any folder (install.ps1 installs it like the installer does).
$name = "VRPerformanceLogger-$version"
$stage = Join-Path $dist $name
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item (Join-Path $repo "bin\VRPerformanceLogger.exe") $stage
foreach ($f in "config.ini", "README.md", "LICENSE", "install.ps1") { Copy-Item (Join-Path $repo $f) $stage }
foreach ($d in "viewer", "locales") { Copy-Item (Join-Path $repo $d) (Join-Path $stage $d) -Recurse }
$zip = Join-Path $dist "$name-portable.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip
Remove-Item $stage -Recurse -Force

# Installer.
if (-not $Iscc) {
    $Iscc = @((Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
              (Join-Path ${env:ProgramFiles(x86)} "Inno Setup 6\ISCC.exe"),
              (Join-Path $env:ProgramFiles "Inno Setup 6\ISCC.exe")) | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $Iscc) { throw "Inno Setup 6 (ISCC.exe) not found: install it or pass -Iscc" }
& $Iscc /Q "/DAppVersion=$version" "/DRepo=$repo" "/DOut=$dist" (Join-Path $repo "installer\vrpl.iss")
if ($LASTEXITCODE -ne 0) { throw "installer build failed" }

foreach ($f in (Join-Path $dist "VRPerformanceLogger-$version-setup.exe"), $zip) {
    $h = (Get-FileHash $f -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host ("{0}  {1}  {2:N0} KB" -f $h, (Split-Path $f -Leaf), ((Get-Item $f).Length / 1KB))
}
