<#
.SYNOPSIS
  Builds the Scribe installer: releases/Scribe-win-Setup.exe.

.DESCRIPTION
  Publishes a self-contained Release build (no .NET install needed on the target) and packs it
  with Velopack (https://velopack.io). Running the Setup.exe installs Scribe for the current
  user without admin rights into %LOCALAPPDATA%\Scribe, adds a Start menu entry and an entry
  in Settings > Apps (with Uninstall), and starts Scribe. The speech model is not bundled:
  Scribe downloads it on first start (or finds it in %LOCALAPPDATA%\Scribe\models).
  The small voice detector (models\silero_vad.onnx, from download-models.ps1) is bundled.

  To release a new version, raise <Version> in src/Scribe.App/Scribe.App.csproj and run this
  with -Publish: it uploads the release to GitHub (https://github.com/lennard-dev/dictate/releases),
  and installed copies update themselves from there. -Publish uses the token of the GitHub CLI
  (gh auth login). Without -Publish, run the new Setup.exe to update by hand.

  Needs the .NET 10 SDK. vpk comes from the repo's tool manifest (dotnet tool restore).
#>
param([switch]$Publish)
$ErrorActionPreference = 'Stop'
$repoUrl = 'https://github.com/lennard-dev/dictate'

$repo = Resolve-Path (Join-Path $PSScriptRoot '..')
$project = Join-Path $repo 'src\Scribe.App\Scribe.App.csproj'
$publishDir = Join-Path $repo 'artifacts\publish'
$releases = Join-Path $repo 'releases'

[xml]$csproj = Get-Content $project
$version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw 'No <Version> in Scribe.App.csproj' }
Write-Host "Dictate $version"

# Without it the app still works, but only types on release. Refuse to ship that by accident.
if (-not (Test-Path (Join-Path $repo 'models\silero_vad.onnx'))) {
    throw 'models\silero_vad.onnx is missing: run ./scripts/download-models.ps1 first'
}

Push-Location $repo
try {
    dotnet tool restore | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'dotnet tool restore failed' }

    if ($Publish) {
        $token = (gh auth token)
        if ($LASTEXITCODE -ne 0 -or -not $token) { throw 'No GitHub token: run gh auth login' }
        # The previous release, so vpk can build a small delta package next to the full one.
        dotnet vpk download github --repoUrl $repoUrl --outputDir $releases --token $token
        if ($LASTEXITCODE -ne 0) { Write-Warning 'No previous release downloaded; publishing without a delta' }
    }

    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    dotnet publish $project -c Release -r win-x64 --self-contained true -o $publishDir --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed (exit code $LASTEXITCODE)" }

    dotnet vpk pack `
        --packId Scribe `
        --packVersion $version `
        --runtime win-x64 `
        --packTitle Dictate `
        --packAuthors 'lennard-dev' `
        --packDir $publishDir `
        --mainExe Scribe.exe `
        --icon (Join-Path $repo 'assets\scribe.ico') `
        --shortcuts StartMenuRoot `
        --outputDir $releases
    if ($LASTEXITCODE -ne 0) { throw "vpk pack failed (exit code $LASTEXITCODE)" }

    if ($Publish) {
        dotnet vpk upload github --repoUrl $repoUrl --outputDir $releases --token $token `
            --publish --releaseName "Dictate $version" --tag "v$version"
        if ($LASTEXITCODE -ne 0) { throw "vpk upload failed (exit code $LASTEXITCODE)" }
        Write-Host "Published: $repoUrl/releases/tag/v$version"
    }
}
finally {
    Pop-Location
}

Write-Host ""
Write-Host "Installer: $(Join-Path $releases 'Scribe-win-Setup.exe')"
