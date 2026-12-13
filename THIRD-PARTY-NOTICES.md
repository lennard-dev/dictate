# Third-party notices

Scribe's own code is under the MIT license (see [LICENSE](LICENSE)). The installer bundles, or Scribe downloads, the following work by others. Each keeps its own license.

## Bundled in the installer

| Component | Use | License |
|---|---|---|
| [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx) (NuGet `org.k2fsa.sherpa.onnx`, with native libraries) | Runs the speech and voice-activity models | [Apache License 2.0](https://github.com/k2-fsa/sherpa-onnx/blob/master/LICENSE) |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime) (inside sherpa-onnx) | Model inference | [MIT](https://github.com/microsoft/onnxruntime/blob/main/LICENSE) |
| [Silero VAD](https://github.com/snakers4/silero-vad) (`silero_vad.onnx`, from the sherpa-onnx releases) | Finds the pauses between phrases | [MIT](https://github.com/snakers4/silero-vad/blob/master/LICENSE) |
| [NAudio](https://github.com/naudio/NAudio) (`NAudio.Core`, `NAudio.Wasapi`) | Microphone and playback levels | [MIT](https://github.com/naudio/NAudio/blob/master/license.txt) |
| [Velopack](https://github.com/velopack/velopack) | Installer and updates | [MIT](https://github.com/velopack/velopack/blob/develop/LICENSE) |
| [Anthropic C# SDK](https://github.com/anthropics/anthropic-sdk-csharp) (NuGet `Anthropic`) | Optional rewrite feature (Claude API) | [Apache License 2.0](https://licenses.nuget.org/Apache-2.0) |
| .NET runtime and `System.Numerics.Tensors` | Runtime (the installer is self-contained) | [MIT](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT) |

Copyright for sherpa-onnx: Xiaomi Corporation and the k2-fsa contributors. Its Apache 2.0 license text is at the link above.

## Downloaded on first start

**NVIDIA Parakeet TDT 0.6B v3** (int8 ONNX export by the sherpa-onnx project), from the [sherpa-onnx GitHub releases](https://github.com/k2-fsa/sherpa-onnx/releases). The model weights are by NVIDIA and licensed [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/). The original model: [nvidia/parakeet-tdt-0.6b-v3](https://huggingface.co/nvidia/parakeet-tdt-0.6b-v3). Scribe does not change the model; it checks the downloaded files against pinned SHA-256 hashes.

## Development only (not shipped)

xUnit (Apache 2.0), Microsoft.NET.Test.Sdk and coverlet (MIT) for the tests. The benchmark (`bench/`) can also run Whisper large-v3-turbo (MIT, OpenAI) and uses [Tatoeba](https://tatoeba.org) recordings, which carry individual Creative Commons licenses (some non-commercial) and are never committed.
