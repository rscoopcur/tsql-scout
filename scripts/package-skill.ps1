param(
    [string]$Configuration = "Release",
    [string[]]$Runtime = @("win-x64", "linux-x64"),
    [string]$OutputRoot = ""
)

$ErrorActionPreference = "Stop"

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptRoot

if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot "dist"
}

$skillPackageRoot = Join-Path $OutputRoot "tsql-scout-skill"
$skillOutputDir = Join-Path $skillPackageRoot "tsql-scout"
$skillSourceDir = Join-Path $repoRoot "skills\tsql-scout"
$skillAgentsSourceDir = Join-Path $skillSourceDir "agents"
$skillAgentsOutputDir = Join-Path $skillOutputDir "agents"
$projectPath = Join-Path $repoRoot "TsqlScout.csproj"

New-Item -ItemType Directory -Force -Path $skillAgentsOutputDir | Out-Null
Copy-Item (Join-Path $skillSourceDir "SKILL.md") $skillOutputDir -Force
Copy-Item (Join-Path $skillAgentsSourceDir "openai.yaml") $skillAgentsOutputDir -Force

$bundledExecutables = @()

foreach ($rid in $Runtime) {
    $publishDir = Join-Path $OutputRoot ("publish\" + $rid)
    $bundledBinDir = Join-Path $skillOutputDir ("assets\bin\" + $rid)
    $publishedPath = if ($rid -like "win-*") {
        Join-Path $publishDir "tsql-scout.exe"
    } else {
        Join-Path $publishDir "tsql-scout"
    }
    $bundledPath = if ($rid -like "win-*") {
        Join-Path $bundledBinDir "tsql-scout.exe"
    } else {
        Join-Path $bundledBinDir "tsql-scout"
    }

    New-Item -ItemType Directory -Force -Path $publishDir | Out-Null
    New-Item -ItemType Directory -Force -Path $bundledBinDir | Out-Null

    Write-Host "Publishing standalone single-file executable for $rid..."
    dotnet publish $projectPath `
        -c $Configuration `
        -r $rid `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:PublishTrimmed=false `
        -o $publishDir

    if ($LASTEXITCODE -ne 0) { throw "Publish failed for $rid." }
    if (-not (Test-Path $publishedPath)) {
        throw "Expected published executable not found: $publishedPath"
    }

    Copy-Item $publishedPath $bundledPath -Force
    $bundledExecutables += $bundledPath
}

@"
Package created successfully.

Standalone executables:
  $($bundledExecutables -join "`n  ")

Skill package root to upload to a repository:
  $skillPackageRoot

Skill folder inside the package:
  $skillOutputDir
"@ | Write-Host
