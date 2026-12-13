<#
.SYNOPSIS
  Record your own benchmark clips: shows a sentence, you read it aloud.

.DESCRIPTION
  For each prompt: press Enter to start, read the sentence, press q to stop.
  Writes data/bench/mine/<lang>-<n>.wav (16 kHz mono) and the reference .txt.
  Language prefixes: de, en, mix (German with English words). Prompts can be
  edited in scripts/bench-prompts.txt (format: lang<TAB>sentence).

  Then run the benchmark on them:
    dotnet run -c Release --project bench/Scribe.Bench -- --engine parakeet --data data/bench/mine

.EXAMPLE
  ./scripts/record-bench-clips.ps1                       # lists microphones, uses the first
  ./scripts/record-bench-clips.ps1 -Microphone "Microphone (USB Headset)"
#>
param(
    [string]$Microphone,
    [string]$Prompts = (Join-Path $PSScriptRoot 'bench-prompts.txt'),
    [string]$OutDir = (Join-Path $PSScriptRoot '..\data\bench\mine')
)

$ErrorActionPreference = 'Stop'

if (-not $Microphone) {
    $devices = (ffmpeg -hide_banner -list_devices true -f dshow -i dummy 2>&1) |
        ForEach-Object { "$_" } |
        Where-Object { $_ -match '"(.+)" \(audio\)' } |
        ForEach-Object { $Matches[1] }
    if (-not $devices) { throw 'No microphones found by ffmpeg.' }
    Write-Host 'Microphones:'
    $devices | ForEach-Object { Write-Host "  $_" }
    $Microphone = @($devices)[0]
    Write-Host "Using: $Microphone  (pass -Microphone to choose another)`n"
}

New-Item -ItemType Directory -Force $OutDir | Out-Null
$counter = @{}
foreach ($line in Get-Content $Prompts -Encoding UTF8) {
    if (-not $line.Trim() -or $line.StartsWith('#')) { continue }
    $lang, $text = $line -split "`t", 2
    $counter[$lang] = 1 + [int]$counter[$lang]
    $name = '{0}-{1:D2}' -f $lang, $counter[$lang]
    $wav = Join-Path $OutDir "$name.wav"
    if (Test-Path $wav) { Write-Host "skip $name (exists)"; continue }

    Write-Host "[$name] $text" -ForegroundColor Cyan
    Read-Host 'Enter to start, then q to stop' | Out-Null
    ffmpeg -hide_banner -loglevel error -f dshow -i "audio=$Microphone" -ac 1 -ar 16000 -sample_fmt s16 -y $wav
    [IO.File]::WriteAllText((Join-Path $OutDir "$name.txt"), $text, [Text.UTF8Encoding]::new($false))
}
Write-Host "Done. Clips in $OutDir"
