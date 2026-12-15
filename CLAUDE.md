# Scribe

Windows tray app for push-to-talk dictation: local by default, optionally online (Deepgram) and cleaned up by Claude with the user's own keys. C# / .NET 10. Tray in WinForms, windows in WPF (Fluent theme) on the same UI thread.

## Commands

- Build: `dotnet build`
- Test: `dotnet test`
- Run: `dotnet run --project src/Scribe.App` (quit the installed Scribe first: one instance at a time)
- Installer: `./scripts/build-installer.ps1` (Velopack, output in `releases/`, git-ignored)
- Models: `./scripts/download-models.ps1` (into `models/`, git-ignored, never commit)
- Engine benchmark: `dotnet run -c Release --project bench/Scribe.Bench -- --engine parakeet --threads 4` (setup in `docs/benchmark.md`)

## Layout

- `src/Scribe.Core`: platform-free logic (`TriggerStateMachine`, pipeline interfaces). Everything testable goes here.
- `src/Scribe.App`: Win32 glue (low-level hooks, audio, SendInput, tray, WPF windows in `UI/`). Composition root.
- `tests/Scribe.Core.Tests`: xUnit tests for Core.
- `bench/Scribe.Bench`: engine benchmark console app (not in the solution, to keep `dotnet build` light).
- `docs/research.md`, `docs/architecture.md`: background and roadmap. Read architecture.md before adding features.

## Rules

- Low-level hook callbacks must return immediately. Windows removes slow hooks silently. No I/O, clipboard, model calls or locks inside them; hand off to a worker.
- The hooks live on their own "Scribe hooks" thread (`InputHookThread`). Never run other work on it. Clipboard calls belong on the UI thread (see docs/architecture.md, Threads).
- Never log or persist dictated text. The log holds timings and errors only.
- Every online step is off by default, needs the user's own key, and falls back to the local result. An outage never loses a dictation.
- The speech model loads once at startup and stays warm. Never load per utterance.
- Recording starts on the button press. Push-to-talk only: the release always stops it.
- Restore the user's clipboard after pasting, and only after the target has read the dictation (delayed rendering, see docs/architecture.md, Inserting text).
- Paste only into the window that was in front when the button was pressed.
- Load models only from places the user controls (`%SCRIBE_MODELS%`, `%LOCALAPPDATA%\Scribe\models`, the repo in Debug). Downloaded models are checked against pinned SHA-256 hashes.
- New behaviour in Core gets a test first.
- huggingface.co is blocked on the network this is developed on. Get models from GitHub releases (sherpa-onnx) unless the user says otherwise.
