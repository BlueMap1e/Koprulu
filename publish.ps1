param(
    [switch]$FrameworkDependent,
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csproj = Get-Content -LiteralPath (Join-Path $root "Koprulu.App\Koprulu.App.csproj")
    $Version = ($csproj.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
    if ([string]::IsNullOrWhiteSpace($Version)) { $Version = "1.3.1" }
}

Write-Host "=== 1. Running unit tests (v$Version) ===" -ForegroundColor Cyan
dotnet test -c Release
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

$publishRoot = Join-Path $root "publish"
$stagingBuild = Join-Path $publishRoot "_staging_build"
$stagingZip = Join-Path $publishRoot "_staging_zip"
$outDir = Join-Path $publishRoot "Koprulu-win-x64"

if (Test-Path $stagingBuild) { Remove-Item $stagingBuild -Recurse -Force }
if (Test-Path $stagingZip) { Remove-Item $stagingZip -Recurse -Force }

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "=== 2. Publishing Koprulu.exe (SelfContained=$selfContained) ===" -ForegroundColor Cyan

dotnet publish "Koprulu.App\Koprulu.App.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained $selfContained `
    -p:Version=$Version `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -o $stagingBuild

if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

# Update publish\Koprulu-win-x64 without wiping local portable data\ or Koprulu.portable
New-Item -ItemType Directory -Path $outDir -Force | Out-Null
$stagedExe = Join-Path $stagingBuild "Koprulu.exe"
$localExe = Join-Path $outDir "Koprulu.exe"
Copy-Item -LiteralPath $stagedExe -Destination $localExe -Force

# 2a. Standalone Portable EXE
$portableExe = Join-Path $publishRoot "Koprulu-Portable-win-x64.exe"
Copy-Item -LiteralPath $stagedExe -Destination $portableExe -Force

# 2b. Portable Zip Archive (includes Koprulu.portable marker so unzipped folder stores data locally)
New-Item -ItemType Directory -Path $stagingZip -Force | Out-Null
Copy-Item -LiteralPath $stagedExe -Destination (Join-Path $stagingZip "Koprulu.exe") -Force
Set-Content -LiteralPath (Join-Path $stagingZip "Koprulu.portable") -Value "Delete this file to store settings under %AppData%\Koprulu instead of .\data." -Encoding UTF8
Copy-Item -LiteralPath (Join-Path $root "LICENSE") -Destination (Join-Path $stagingZip "LICENSE") -Force
Copy-Item -LiteralPath (Join-Path $root "README.md") -Destination (Join-Path $stagingZip "README.md") -Force

$zipPath = Join-Path $publishRoot "Koprulu-Portable-win-x64.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$stagingZip\*" -DestinationPath $zipPath

# 2c. Optional Inno Setup Installer (if ISCC.exe is installed locally)
$isccCandidates = @(
    (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "D:\Scoop\apps\inno-setup\current\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$installerPath = Join-Path $publishRoot "Koprulu-Setup-win-x64.exe"
$iscc = $isccCandidates | Select-Object -First 1
if ($iscc) {
    Write-Host "=== 3. Building Installer with Inno Setup ===" -ForegroundColor Cyan
    & $iscc "/DAppVersion=$Version" "/DSourceExe=$stagedExe" "/DOutputDir=$publishRoot" (Join-Path $root "installer\Koprulu.iss")
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed." }
} else {
    Write-Host "=== 3. Skipping local Installer (ISCC.exe not found; CI will build it) ===" -ForegroundColor Yellow
}

if (Test-Path $stagingBuild) { Remove-Item $stagingBuild -Recurse -Force }
if (Test-Path $stagingZip) { Remove-Item $stagingZip -Recurse -Force }

Write-Host "=== 4. Done ===" -ForegroundColor Green
Write-Host "Local EXE:    $localExe"
Write-Host "Portable EXE: $portableExe"
Write-Host "Portable Zip: $zipPath"
if ($iscc -and (Test-Path $installerPath)) {
    Write-Host "Installer:    $installerPath"
}
