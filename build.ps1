# Builds VRPerformanceLogger.exe with the C# compiler that ships with Windows (.NET Framework 4.8). No SDK needed.
$ErrorActionPreference = "Stop"
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
$bin = Join-Path $PSScriptRoot "bin"
New-Item -ItemType Directory -Force $bin | Out-Null
$sources = Get-ChildItem (Join-Path $PSScriptRoot "src") -Filter *.cs -Recurse | ForEach-Object { $_.FullName }
$out = Join-Path $bin "VRPerformanceLogger.exe"
$icon = Join-Path $PSScriptRoot "assets\vrpl.ico"
& $csc /nologo /target:winexe /platform:x64 /optimize+ /warn:4 "/out:$out" "/win32icon:$icon" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    $sources
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Copy-Item (Join-Path $PSScriptRoot "config.ini") $bin -Force
Write-Host "built $out"
