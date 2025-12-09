# Build and Deploy Slots And Daggers Accessibility Mod
# This script compiles the mod and copies it to the game folder

$ErrorActionPreference = "Stop"

# Paths
$projectDir = "E:\Game codes\Slots And Daggers\AccessibilityMod"
$gameCodeDir = "E:\Game codes\Slots And Daggers"
$gameDir = "E:\Games\Slots.and.Daggers.v1.0.19"
$modsDir = "$gameDir\Mods"
$csprojFile = "$projectDir\SlotsAndDaggersAccessibilityMod.csproj"
$tolkDll = "$gameCodeDir\Tolk.dll"
$nvda32Dll = "$gameCodeDir\nvdaControllerClient32.dll"
$nvda64Dll = "$gameCodeDir\nvdaControllerClient64.dll"

Write-Host "======================================" -ForegroundColor Cyan
Write-Host "Building Slots And Daggers Accessibility Mod" -ForegroundColor Cyan
Write-Host "======================================" -ForegroundColor Cyan
Write-Host ""

# Check if .NET SDK is available
Write-Host "Checking for .NET SDK..." -ForegroundColor Yellow
$dotnetVersion = dotnet --version 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Host "ERROR: .NET SDK not found. Please install .NET 6.0 SDK or later." -ForegroundColor Red
    Write-Host "Download from: https://dotnet.microsoft.com/download" -ForegroundColor Red
    exit 1
}
Write-Host ".NET SDK version $dotnetVersion found" -ForegroundColor Green
Write-Host ""

# Build the project
Write-Host "Building the mod..." -ForegroundColor Yellow
Set-Location $projectDir

dotnet build "$csprojFile" -c Release

if ($LASTEXITCODE -ne 0) {
    Write-Host "ERROR: Build failed!" -ForegroundColor Red
    exit 1
}

Write-Host "Build completed successfully!" -ForegroundColor Green
Write-Host ""

# Create Mods directory if it doesn't exist
Write-Host "Preparing game directories..." -ForegroundColor Yellow
if (-not (Test-Path $modsDir)) {
    Write-Host "Creating Mods directory: $modsDir" -ForegroundColor Yellow
    New-Item -ItemType Directory -Path $modsDir -Force | Out-Null
}

# Find the built DLL
$builtDll = "$projectDir\bin\Release\net6.0\SlotsAndDaggersAccessibilityMod.dll"

if (-not (Test-Path $builtDll)) {
    Write-Host "ERROR: Built DLL not found at $builtDll" -ForegroundColor Red
    exit 1
}

# Copy the mod DLL to Mods folder
Write-Host "Copying mod to game directory..." -ForegroundColor Yellow
Copy-Item $builtDll -Destination $modsDir -Force
Write-Host "Mod DLL copied to: $modsDir" -ForegroundColor Green

# Copy TOLK and NVDA DLLs to game root directory
Write-Host "Copying TOLK and screen reader dependencies..." -ForegroundColor Yellow

if (Test-Path $tolkDll) {
    Copy-Item $tolkDll -Destination $gameDir -Force
    Write-Host "Tolk.dll copied to game directory" -ForegroundColor Green
} else {
    Write-Host "WARNING: Tolk.dll not found at $tolkDll" -ForegroundColor Red
}

if (Test-Path $nvda32Dll) {
    Copy-Item $nvda32Dll -Destination $gameDir -Force
    Write-Host "nvdaControllerClient32.dll copied to game directory" -ForegroundColor Green
} else {
    Write-Host "WARNING: nvdaControllerClient32.dll not found" -ForegroundColor Yellow
}

if (Test-Path $nvda64Dll) {
    Copy-Item $nvda64Dll -Destination $gameDir -Force
    Write-Host "nvdaControllerClient64.dll copied to game directory" -ForegroundColor Green
} else {
    Write-Host "WARNING: nvdaControllerClient64.dll not found" -ForegroundColor Yellow
}

Write-Host ""
Write-Host "======================================" -ForegroundColor Cyan
Write-Host "Deployment Complete!" -ForegroundColor Green
Write-Host "======================================" -ForegroundColor Cyan
Write-Host ""
Write-Host "Mod installed to: $modsDir" -ForegroundColor Green
Write-Host ""
Write-Host "To use the mod:" -ForegroundColor Yellow
Write-Host "1. Make sure MelonLoader is installed in the game directory" -ForegroundColor White
Write-Host "2. Launch Slots and Daggers" -ForegroundColor White
Write-Host "3. The accessibility mod will load automatically" -ForegroundColor White
Write-Host "4. Make sure a screen reader (NVDA, JAWS, etc.) is running" -ForegroundColor White
Write-Host ""
Write-Host "Press any key to exit..." -ForegroundColor Yellow
$null = $Host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")
