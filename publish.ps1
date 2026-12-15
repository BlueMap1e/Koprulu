param(
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

Write-Host "=== 1. Running unit tests ===" -ForegroundColor Cyan
dotnet test -c Release
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

$outDir = Join-Path $root "publish\Koprulu-win-x64"
if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }

$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "=== 2. Publishing Koprulu.exe (SelfContained=$selfContained) ===" -ForegroundColor Cyan

dotnet publish "Koprulu.App\Koprulu.App.csproj" `
    -c Release `
    -r win-x64 `
    --self-contained $selfContained `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none `
    -o $outDir

if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

$zipPath = Join-Path $root "publish\Koprulu-win-x64.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$outDir\*" -DestinationPath $zipPath

Write-Host "=== 3. Done ===" -ForegroundColor Green
Write-Host "Executable: $outDir\Koprulu.exe"
Write-Host "Archive:    $zipPath"
