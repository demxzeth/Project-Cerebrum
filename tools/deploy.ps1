[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",

    [string]$Platform = "x64",

    [string]$DistDir = "",

    [string]$GameBinDir = "",

    [switch]$CopyToGame
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$modProject = Join-Path $repoRoot "src\Cerebrum.Mod\Cerebrum.Mod.csproj"

if ([string]::IsNullOrWhiteSpace($DistDir)) {
    $DistDir = Join-Path $repoRoot "dist\Longhouse\Mods\ProjectCerebrum"
}

Write-Host "[deploy] Building Cerebrum.Mod ($Configuration|$Platform)..." -ForegroundColor Cyan
& dotnet build $modProject -c $Configuration -p:Platform=$Platform
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

$candidateOutDirs = @(
    (Join-Path $repoRoot "src\Cerebrum.Mod\bin\$Platform\$Configuration\net8.0"),
    (Join-Path $repoRoot "src\Cerebrum.Mod\bin\$Configuration\net8.0")
)

$buildOutDir = $candidateOutDirs | Where-Object { Test-Path (Join-Path $_ "Cerebrum.Mod.dll") } | Select-Object -First 1
if (-not $buildOutDir) {
    throw "Could not locate Cerebrum.Mod.dll in expected output directories: $($candidateOutDirs -join ', ')"
}

Write-Host "[deploy] Build output: $buildOutDir" -ForegroundColor Gray

if (Test-Path $DistDir) {
    Remove-Item -Recurse -Force $DistDir
}
New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

$requiredFiles = @(
    "Cerebrum.Mod.dll",
    "Cerebrum.Core.dll",
    "mod.json"
)

foreach ($file in $requiredFiles) {
    $src = Join-Path $buildOutDir $file
    if (-not (Test-Path $src)) {
        throw "Required build artifact not found: $src"
    }
    Copy-Item -Path $src -Destination $DistDir -Force
}

# Copy optional PDBs if present
Get-ChildItem -Path $buildOutDir -Filter "Cerebrum.*.pdb" -ErrorAction SilentlyContinue | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination $DistDir -Force
}

Write-Host "[deploy] Staged mod to: $DistDir" -ForegroundColor Green
Get-ChildItem -Path $DistDir -Recurse -File | ForEach-Object {
    $rel = $_.FullName.Substring($DistDir.Length).TrimStart('\')
    Write-Host "  - $rel"
}

if ($CopyToGame -or -not [string]::IsNullOrWhiteSpace($GameBinDir)) {
    if ([string]::IsNullOrWhiteSpace($GameBinDir)) {
        # Prefer the 2.7.0.5 install when present; fall back to the 2.1.1.2 install.
        $candidates = @(
            "Y:\Medieval Dynasty2705\Medieval_Dynasty\Binaries\Win64",
            "Y:\Medieval Dynasty\Medieval_Dynasty\Binaries\Win64"
        )
        $GameBinDir = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
        if ([string]::IsNullOrWhiteSpace($GameBinDir)) {
            $GameBinDir = $candidates[0]
        }
    }

    if (-not (Test-Path $GameBinDir)) {
        throw "GameBinDir does not exist: $GameBinDir"
    }

    $gameModDir = Join-Path $GameBinDir "Mods\ProjectCerebrum"
    if (-not (Test-Path $gameModDir)) {
        New-Item -ItemType Directory -Force -Path $gameModDir | Out-Null
    }
    # Preserve user data (config.json, prompts.json, saves/, cerebrum.log) in gameModDir; only overwrite staged binaries/assets.
    Copy-Item -Path (Join-Path $DistDir "*") -Destination $gameModDir -Recurse -Force

    Write-Host "[deploy] Deployed mod to game directory: $gameModDir" -ForegroundColor Green
}
