<#
.SYNOPSIS
  Downloads speech models into ./models (not committed).

.DESCRIPTION
  parakeet-v3    NVIDIA Parakeet TDT 0.6B v3, int8 ONNX (default engine). ~465 MB.
                 25 European languages incl. German and English, auto language detection, CPU.
  whisper-turbo  OpenAI Whisper large-v3-turbo, ONNX export for sherpa-onnx (comparison). 99 languages.

  Always also fetches silero_vad.onnx (630 KB), the voice detector Scribe ships next to
  Scribe.exe to type each phrase while the button is still held.

  All files come from the sherpa-onnx GitHub releases.

.EXAMPLE
  ./scripts/download-models.ps1
  ./scripts/download-models.ps1 -Models parakeet-v3, whisper-turbo
#>
param(
    [ValidateSet('parakeet-v3', 'whisper-turbo')]
    [string[]]$Models = @('parakeet-v3'),
    [string]$ModelsDir = (Join-Path $PSScriptRoot '..\models')
)

$ErrorActionPreference = 'Stop'
$archives = @{
    'parakeet-v3'   = 'sherpa-onnx-nemo-parakeet-tdt-0.6b-v3-int8'
    'whisper-turbo' = 'sherpa-onnx-whisper-turbo'
}

# SHA-256 of the files the app loads (same values as src/Scribe.App/Speech/ModelDownloader.cs).
$expected = @{
    'parakeet-v3' = @{
        'encoder.int8.onnx' = '1AFBE69C1FFDABEE94755F42E4DAF1D93549131A3DA11356BDA84FCEF0F2C479'
        'decoder.int8.onnx' = '0222A86147299D4DEE90EDF95B6D13827EDB42AD8B7C9CF0B2582F030937C0B5'
        'joiner.int8.onnx'  = 'CBD02F3696E9944970111FB439D9C3FD365A80374565F13F2B9C7007D253FC98'
        'tokens.txt'        = 'D58544679EA4BC6AC563D1F545EB7D474BD6CFA467F0A6E2C1DC1C7D37E3C35D'
    }
}

New-Item -ItemType Directory -Force $ModelsDir | Out-Null

# Voice detector, a single file (same hash as src/Scribe.App/Speech/VoiceDetector.cs).
$vad = Join-Path $ModelsDir 'silero_vad.onnx'
$vadHash = '9E2449E1087496D8D4CABA907F23E0BD3F78D91FA552479BB9C23AC09CBB1FD6'
if ((Test-Path $vad) -and (Get-FileHash $vad -Algorithm SHA256).Hash -eq $vadHash) {
    Write-Host "[silero-vad] already present: $vad"
} else {
    Write-Host '[silero-vad] downloading'
    curl.exe -sS -L --fail --proto =https --tlsv1.2 -o $vad 'https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx'
    if ($LASTEXITCODE -ne 0) { throw "[silero-vad] download failed (curl exit $LASTEXITCODE)" }
    if ((Get-FileHash $vad -Algorithm SHA256).Hash -ne $vadHash) {
        Remove-Item $vad
        throw '[silero-vad] does not match the expected checksum; removed the download'
    }
    Write-Host '[silero-vad] checksum ok'
}

foreach ($model in $Models) {
    $name = $archives[$model]
    $target = Join-Path $ModelsDir $name
    if (Test-Path (Join-Path $target '*tokens.txt')) {
        Write-Host "[$model] already present: $target"
        continue
    }

    $url = "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/$name.tar.bz2"
    $archive = Join-Path $ModelsDir "$name.tar.bz2"
    Write-Host "[$model] downloading $url"
    # -sS: no progress meter on stderr (Windows PowerShell treats native stderr as an error).
    curl.exe -sS -L --fail --proto =https --tlsv1.2 -o $archive $url
    if ($LASTEXITCODE -ne 0) { throw "[$model] download failed (curl exit $LASTEXITCODE)" }

    Write-Host "[$model] extracting"
    tar.exe -xjf $archive -C $ModelsDir
    if ($LASTEXITCODE -ne 0) { throw "[$model] extract failed (tar exit $LASTEXITCODE)" }
    Remove-Item $archive

    if ($expected.ContainsKey($model)) {
        foreach ($file in $expected[$model].Keys) {
            $hash = (Get-FileHash (Join-Path $target $file) -Algorithm SHA256).Hash
            if ($hash -ne $expected[$model][$file]) {
                Remove-Item $target -Recurse -Force
                throw "[$model] $file does not match the expected checksum; removed the download"
            }
        }
        Write-Host "[$model] checksums ok"
    }

    Write-Host "[$model] done: $target"
}
