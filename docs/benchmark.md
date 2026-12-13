# Engine benchmark (issue #1)

Run 2026-12-11 on the test machine: Intel Core Ultra 5 238V (4 P-cores + 4 LP E-cores), 32 GB RAM, on AC power, Windows "Balanced" power plan. CPU only, sherpa-onnx 2.0.4 (C# NuGet), both models int8.

## Result

**Default engine: Parakeet TDT 0.6B v3, 4 threads.** About 0.3 s from releasing the button to text for a typical sentence, about 1 s for 15-30 s of speech. Whisper large-v3-turbo on CPU is 8x slower and not more accurate.

| Engine | Threads | WER de | WER en | Median wait, clips < 10 s | Median wait, clips >= 10 s | Worst case | Load | RAM after load |
|---|---|---|---|---|---|---|---|---|
| **Parakeet v3 int8** | **4** | **3.1 %** | **1.0 %** | **320 ms** | **963 ms** | 1.9 s | 2.0 s | 694 MB |
| Parakeet v3 int8 | 3 | 3.1 % | 1.0 % | 294 ms | 1164 ms | 2.3 s | 2.2 s | 694 MB |
| Parakeet v3 int8 | 2 | 3.1 % | 1.0 % | 321 ms | 1223 ms | 2.4 s | 4.6 s | 695 MB |
| Parakeet v3 int8 | 6 | 3.1 % | 1.0 % | 960 ms | 1851 ms | 2.7 s | 4.2 s | 695 MB |
| Parakeet v3 int8 | 8 | 3.1 % | 1.0 % | 774 ms | 1463 ms | 2.0 s | 2.2 s | 695 MB |
| Whisper large-v3-turbo int8 | 4 | 3.4 % | 2.6 % | 2526 ms | 7362 ms | 10.4 s | 2.4 s | 1047 MB |
| Whisper large-v3-turbo int8 | 8 | 3.4 % | 2.6 % | 3497 ms | 8702 ms | 12.4 s | 3.0 s | 1048 MB |

"Wait" is the time from complete audio to text: what the user waits for after letting go of the button. Median of 3 runs per clip after one warm-up. WER is word error rate after lowercasing and removing punctuation.

## Observations

- **More threads is slower beyond 4.** Work spread onto the low-power E-cores holds back the P-cores. Use 4 (or 3).
- **Whisper drops formatting.** On several clips Whisper returned all lowercase with no punctuation (`marias buch ist nie veröffentlicht worden ich war...`). Parakeet kept casing and punctuation on every clip. For dictation into emails this matters more than the WER difference.
- **Parakeet errors were small**: `Nilpferden` -> `Nebwerden`, `Tank tops` -> `Ting tops`, `honor` -> `honour`, `wait-and-see` -> `wet and see`. Some counted "errors" are the speaker deviating from the reference text (both engines heard "Dieses Bier *hier* hat einen *sehr* herben Geschmack").
- **Memory**: Parakeet stays below 1.5 GB peak. Fine to keep loaded all day.
- Load time of ~2 s happens once at app start.

## Test set

36 clips from [Tatoeba](https://tatoeba.org) (community recordings by native speakers, each under its own Creative Commons license, some non-commercial; used locally, never committed):

- 15 German and 15 English single sentences, 9+ words, no digits, 2-17 s.
- 3 German and 3 English "long" clips: five sentences by one speaker joined with short pauses, 12-29 s.
- German has only 12 speakers with audio on Tatoeba, so speaker variety is limited there.

Built by `scripts/prepare-bench-data.py`. Audio stays in `data/` (git-ignored).

## Not covered yet

- **Your own voice and microphone**, and **German sentences with English words** (code-switching). Record with `scripts/record-bench-clips.ps1` and rerun with `--data data/bench/mine`.
- **Whisper on the Arc iGPU (Vulkan) or NPU (OpenVINO).** Needs the whisper.cpp model files, which are hosted on huggingface.co; that host was blocked on the network the benchmark ran on. Vulkan was reported at 3-4x over CPU, which would still leave Whisper slower than Parakeet on CPU.
- Read speech only. Spontaneous dictation (hesitations, "ähm", self-corrections) is harder for every engine.

## Reproduce

```powershell
./scripts/download-models.ps1 -Models parakeet-v3, whisper-turbo
# Tatoeba exports into data/bench/raw: sentences_with_audio.csv, deu_sentences.tsv, eng_sentences.tsv
#   https://downloads.tatoeba.org/exports/sentences_with_audio.tar.bz2
#   https://downloads.tatoeba.org/exports/per_language/{deu,eng}/{deu,eng}_sentences.tsv.bz2
python -I scripts/prepare-bench-data.py data/bench/raw data/bench/tatoeba
dotnet run -c Release --project bench/Scribe.Bench -- --engine parakeet --threads 4 --csv data/bench/results/parakeet-t4.csv
dotnet run -c Release --project bench/Scribe.Bench -- --engine whisper  --threads 4 --csv data/bench/results/whisper-t4.csv
```

Options: `--data <dir>` (repeatable), `--lang de|en` (filter clips; for Whisper also fixes the language instead of auto-detect), `--repeats N`, `--models <dir>`.
