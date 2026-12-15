# Research: local push-to-talk dictation on Windows

Date: 2026-12-11. Test machine: Intel Core Ultra 5 238V (Lunar Lake), Arc 130V iGPU, Intel AI Boost NPU, 32 GB RAM, no NVIDIA GPU (so no CUDA).

## Goal

Press a button (ideally a mouse side button) while a text field has focus, speak, and have the text appear as if typed. No confirmation dialog, nothing to click, no waiting. Local only, no internet needed.

## Existing tools

| Tool | What it is | Local | Notes |
|---|---|---|---|
| [Handy](https://github.com/cjpais/Handy) | Tauri 2 / Rust app, MIT, ~42k stars, v0.10.3 (Dec 2026) | Yes | Closest match. Hold hotkey, speak, release, text is pasted. Whisper (Vulkan GPU on Windows) and Parakeet v3 (CPU). Mouse buttons "should work" with the experimental Handy Keys backend ([#623](https://github.com/cjpais/Handy/issues/623)), not clearly documented. Batch only; live preview is a draft PR (#2496). |
| [OpenWhispr](https://openwhispr.com/) | Electron app, whisper.cpp + Parakeet + Nemotron via sherpa-onnx | Local mode | Freemium SaaS since mid-2026, local mode stays free ([review](https://www.getvoibe.com/resources/openwhispr-review/)). |
| [whisper-local](https://github.com/drajb/whisper-local) | Python, faster-whisper, push-to-talk Ctrl+Win | Yes | faster-whisper has no Intel GPU path, so CPU only here. |
| Whisperstream | GPL-3.0 Windows app, Parakeet + Qwen3 ASR on CPU | Yes | Mentioned in vendor comparisons, not evaluated. |
| Wispr Flow | Commercial, cloud | No | Supports Mouse 4/5 as push-to-talk directly ([docs](https://docs.wisprflow.ai/articles/7890049085-set-up-mouse-flow-for-faster-dictation-workflows)). Good UX reference, wrong privacy model. |
| Windows fluid dictation (Win+H) | Built in, on-device on Copilot+ PCs | Yes | English (and Japanese) only per [Microsoft](https://support.microsoft.com/en-US/Accessibility/windows/voice-access/fluid-dictation). No German. |

Takeaway: the UX we want (hold to talk, release to paste) is well established. Handy proves the architecture. What nobody does well yet on Windows: first-class mouse side button triggers, and live streaming text while speaking.

## Speech models

| Model | Size | Languages | Speed on CPU | Fit |
|---|---|---|---|---|
| **Parakeet TDT 0.6B v3** (NVIDIA) | ~465 MB int8 ONNX | 25 European incl. German, auto-detect | Much faster than Whisper on CPU; ~17x real time on an old i7 (self-reported, [source](https://github.com/groxaxo/parakeet-tdt-0.6b-v3-fastapi-openai)) | **Default.** Fast on CPU. For recordings without speech it writes "Yeah.", "Okay." or similar in about one of four cases (27 of 120 clips measured), so the voice detector has to confirm short results. |
| Whisper large-v3-turbo | ~1.6 GB | 99 | Slow on CPU, usable on Arc iGPU via whisper.cpp Vulkan (3-4x vs CPU, [source](https://news.lavx.hu/article/whisper-cpp-1-8-3-unlocks-12x-speedup-for-speech-recognition-on-integrated-amd-and-intel-gpus)) | Fallback for rare languages, accuracy comparison. |
| Nemotron 3.5 ASR Streaming 0.6B (NVIDIA, June 2026) | ~650 MB int8 | 40 locales incl. German | Streaming, text appears while speaking | **Phase 2** for live typing. sherpa-onnx support in C# not yet confirmed. |
| Whisper base/small via OpenVINO on NPU | small | 99 | ~50x real time for base.en on Lunar Lake NPU, 2-3 W ([self-reported](https://github.com/elizaOS/eliza/issues/7633)) | Interesting for battery, lower accuracy. |

**Measured on the test machine** ([benchmark.md](benchmark.md)): Parakeet v3 int8 with 4 threads needs ~320 ms for a sentence and ~1 s for 15-30 s of speech, WER 3.1 % German / 1.0 % English. Whisper large-v3-turbo int8 on CPU needs ~2.5 s / ~7.4 s at WER 3.4 % / 2.6 % and sometimes drops casing and punctuation. Parakeet is the default.

## Runtimes

- **sherpa-onnx** ([k2-fsa](https://github.com/k2-fsa/sherpa-onnx)): ONNX runtime wrapper with official C# bindings (`org.k2fsa.sherpa.onnx` on NuGet, 1.13.x). Runs Parakeet v3 (`nemo_transducer`) and streaming transducers on CPU. Silero VAD included.
- **Whisper.net** ([NuGet](https://www.nuget.org/packages/whisper.net.runtime.vulkan)): whisper.cpp for .NET, 1.9.1. Has Vulkan and OpenVINO runtimes, so Whisper can use the Arc iGPU or NPU.
- **parakeet.cpp** ([mudler](https://github.com/mudler/parakeet.cpp)): ggml port, ~27x faster than whisper.cpp turbo on CPU in one test. C ABI only, younger project.

## Windows mechanics

- **Trigger**: a global `WH_MOUSE_LL` hook sees `WM_XBUTTONDOWN/UP` for Mouse 4/5 and can swallow them so the browser does not go Back. Push-to-talk needs both down and up events. Mouse vendor software (Logi Options+) can remap side buttons first; the workaround is mapping the button to F13 there and binding F13.
- **Insertion**: clipboard + simulated Ctrl+V is fast for long text and works almost everywhere; restore the previous clipboard afterwards. `SendInput` with `KEYEVENTF_UNICODE` is the fallback for fields that block paste. Neither reaches windows running as administrator unless Scribe also runs elevated (UIPI).
- **Latency budget**: the button press starts recording immediately (mic open ~50-100 ms). After release: Parakeet on CPU for a 10 s utterance should be a few hundred ms, plus ~50 ms paste. Keeping the model loaded is essential; cold load takes seconds.
- **Managed (company) laptops**: global hooks plus simulated input plus an unsigned exe can trigger Defender or EDR alerts. Same for Handy.
