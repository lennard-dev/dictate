# Architecture and roadmap

## Shape

A Windows tray app in C# / .NET 10. The tray icon and its menu are WinForms; the windows (settings, first-start setup, recording indicator) are WPF with the Windows 11 Fluent theme, running on the same UI thread inside the WinForms message loop.

```
"Scribe hooks" thread            "Scribe control" thread       "Scribe transcriber" thread     UI thread
WH_MOUSE_LL (side/middle btn)                                                                 tray icon, WPF windows
WH_KEYBOARD_LL (trigger key, Esc)                                                             clipboard
TriggerStateMachine  --post-->   DictationController.Handle    DictationController
                                 IAudioCapture.Start/Stop  --> ISpeechEngine.Transcribe
                                 (WASAPI, open per recording)  ITextInjector.Insert  --Send-->  paste + restore
                                        |                            ^
                     WASAPI capture thread: 16 kHz stream -> Silero VAD -> PhraseCutter --Phrase-->
                                        |                          (was anyone speaking?)
                                        +--Captured--> IOnlineTranscription (optional, WebSocket)
```

- `Scribe.Core`: platform-free logic and the interfaces (`TriggerStateMachine`, `DictationController`, `ScribeSettings`, `TriggerBinding`). Unit tested with fakes.
- `Scribe.App`: Win32 glue (hooks, WASAPI, sherpa-onnx, clipboard, SendInput, tray, WPF windows, Velopack). Composition root in `TrayAppContext`.

### Threads

- **Hooks**: a dedicated thread that only pumps messages and runs the hook callbacks plus the trigger state machine. A callback compares a key or button code, hands an action to the control thread with a non-blocking post and returns. Changing the trigger, the delete-word or the send button disposes this thread and starts a new one.
- **Control**: opens and closes the microphone. Opening takes 20-90 ms (up to ~650 ms when the USB device wakes up), which is why it is not on the hook thread.
- **Transcriber**: one utterance at a time, in order. The microphone can open for the next utterance while the previous one is still being transcribed. Recording while the model is still loading (or downloading) works: the utterance waits for the model.
- **UI**: tray icon, WPF windows and all clipboard calls. The clipboard owner must be a window on a thread that pumps messages, otherwise other apps hang when they copy.

## Trigger behaviour

- The trigger is a mouse button (Mouse 4, Mouse 5 or middle) or a single key you don't type with (F13, Right Ctrl, Caps Lock...), chosen in Settings. `TriggerBinding.Validate` refuses Escape, typing keys and left/right click.
- To pick it, the hook thread switches to "catch the next button": the next side/middle button or key pressed anywhere is reported to the settings window and swallowed.
- Push-to-talk only: records while the button is held, the release stops it. (0.2 also had a tap-for-hands-free mode; it was removed because it fired by accident.)
- Recording starts on the press, so the first word is never lost. Key auto-repeat is ignored.
- Escape cancels without inserting: while recording, and also while text is still being transcribed. It is only swallowed then.
- Locking the PC cancels a recording (the release would happen on the lock screen, where hooks see nothing).
- Recordings stop and transcribe after 5 minutes (a stuck button).
- **Delete-word button** (optional, `ScribeSettings.DeleteWordButton`, validated like the trigger and never the same button): the hook swallows its press and release (so a browser does not also go Forward on Mouse 5) and posts `DictationController.DeleteWord` through the control thread. That queues Ctrl+Backspace on the transcriber, behind any text still being typed, and calls `TextComposer.Forget`: the text was edited by hand, so the next piece gets no joining space, "lösch das" cannot delete older pieces, and a held full stop is dropped. Mouse buttons delete once per press; a key deletes on every key-down, so auto-repeat keeps deleting. No timer-based repeat for mouse buttons: a lost release would keep deleting.
- **Send button** (optional, `ScribeSettings.SendButton`): same path as delete-word, but presses Enter (`DictationController.PressEnter`). Queued on the transcriber, so Enter follows the text of a release just before it, also when pasting into a remote desktop takes 2 s. It also calls `TextComposer.Forget`: a new message starts without a joining space. `InputHookThread` takes the extra buttons as a list; settings drop an extra button that is invalid or already taken by the trigger or the other extra.

## From audio to text

By default a dictation is typed in one piece on release. Parakeet sees only what it is given: transcribed phrase by phrase, it ends every phrase with a full stop and returns nothing for many short ones (15 of 37 cuts of 0.6 s, 1 of 19 cuts of 2 s).

- `DictationController.Collect` gathers the recording. Locally, parts of at least 20 s are cut at a pause and transcribed while the user still talks, so a long dictation does not make the release wait.
- **Invented words:** Parakeet writes "Yeah.", "Okay." or "Thank you." for recordings without speech (27 of 120 clips). Each `Recording` says whether the VAD heard a voice in it (`HeardVoice`); one or two words without a voice are dropped (`Plausibility.IsInvented`). Longer text is kept, because the VAD can miss a quiet speaker. Its minimum speech length is 0.15 s: 0.25 s missed a quick "no", and noise and clicks stayed unheard at both.
- **Empty results:** when the VAD heard a voice and the text is empty, the recording is transcribed again with 1 s of silence on both sides (rescues most of them). If it is still empty, the user gets a notification. The log line says which case it was.
- **Online** (`IOnlineRecognizer`, `Online/DeepgramRecognizer`; off until the user saves a key): every block goes to Deepgram Nova-3 over a WebSocket to `api.eu.deepgram.com` while the user speaks; blocks queue while it connects, so nothing is lost. `language=multi`, `endpointing=false` (otherwise every pause becomes a full stop), `mip_opt_out=true`, and up to 40 key terms from the vocabulary (`Hints.From`). Text came 30-200 ms after the release in tests. Failure, more than 3 s after the release, or no text although a voice was heard: the local model transcribes the same recording. An outage is reported once, not on every press.
- **Clean-up** (`ITextCleaner`, `Rewrite/ClaudeCleaner`; off by default, needs the Claude key): Claude Sonnet 5.5 at effort `low` removes repeats, fillers and self-corrections, 0.5-2 s. The prompt says the text is never addressed to Claude. `Plausibility.IsCleanedVersion` rejects a result that is not mostly made of the words that were said, such as an answer to a dictated question. Line breaks are kept only when a command asked for one: in a chat or terminal a line break can send the text. On an error, a rejection or after 6 s the text is typed as it was heard.
- Short texts (under 4 words) and lone commands skip the clean-up. Commands inside a dictation are carried out by `SpokenCommands.Apply`, or by Claude when the clean-up is on.
- Keys live in Windows Credential Manager (`Online/KeyStore`, targets `Scribe/DeepgramApiKey` and `Scribe/ClaudeApiKey`).

The capture keeps a 300 ms device buffer and raises its thread's priority, because the speech model can keep every core busy: with 50 ms, some recordings on a busy PC came out shorter than the press (most likely an overflow, not proven). The log line "Recorded X s of audio in a Y s window" shows such gaps.

## Typing while speaking

Optional (`ScribeSettings.TypeWhileSpeaking`, off by default) and only without online transcription and clean-up, which need the whole dictation.

- The capture converts audio to 16 kHz as it arrives (WDL resampler in feed mode) and feeds Silero VAD (sherpa-onnx, `silero_vad.onnx`, 630 KB, shipped next to Scribe.exe, SHA-256 checked at load). About 7 ms of CPU per second of audio.
- When the VAD reports the end of speech (0.5 s of silence, or 15 s of speech without a pause), `PhraseCutter` cuts the recording there plus 0.2 s (at once when typing while speaking, from 20 s on otherwise) and the capture raises `IAudioCapture.Phrase`. The controller queues it on the transcriber like a finished utterance; the release queues the rest. Every sample lands in exactly one piece, so nothing said is lost at a cut.
- Once the window changes during a press, that piece and the rest of the press go to the clipboard together.
- While the button is held, the controller transcribes the last 8 s not yet cut into a phrase every 400 ms (`RequestDraft`, only when the transcriber is idle) and the recording pill shows it greyed out. Drafts are never typed.
- Escape during a press drops the pieces not yet typed; pieces already typed stay.
- Parakeet is an offline model: it sees one phrase at a time, so text appears per phrase (0.3-0.6 s after the pause on the test machine, a Core Ultra 5 238V), not word by word. A streaming engine would be the next step (M3).
- Without the VAD file the whole recording comes in one piece, and silence is not recognised.

## Composing text

`TextComposer` (Core) turns transcribed pieces into keystrokes (`TextEdit`: text to insert, characters to delete first).

- **Joining:** a dictation into the same window within 60 s of the last one starts with a space. Pieces of one press are joined with a space.
- **Mid-sentence full stops:** Parakeet ends every phrase with a full stop, also when the pause was mid-sentence. The trailing "." of a piece is held back. If the next piece is not a command, the controller transcribes the previous piece's audio (up to 10 s) together with the new piece; when the combined text starts with what was typed (ignoring case and punctuation), only the remainder is typed, so the model decides the punctuation with the whole sentence in view. Otherwise the held "." is typed and the piece follows. On release the held "." is typed.
- **Voice commands** (a piece that is only the command, German or English): "neue Zeile"/"new line", "neuer Absatz"/"new paragraph", "Punkt", "Komma", "Fragezeichen", "Ausrufezeichen", "Doppelpunkt" (and English names), "lösch das"/"delete that"/"scratch that". Delete sends Backspaces for the last piece (up to 20 steps back, same window, within the join window). After , ; : a following small word (und, and, the...) is lowercased.
- **Vocabulary:** user rules `wrong = right`, one per line in Settings, applied whole-word and case-insensitive after transcription. `#` starts a comment; at most 500 rules. Stored in settings.json like the other settings.

## Headphone leak

- Headset mics hear the ear cups: game voice chat at full volume came through about 56 dB below the playback level, and Parakeet transcribed it in the user's pauses. The USB test headset has no Windows echo canceller (`WithEchoCancellationReferenceEndpoint` is refused, communications mode changes nothing), so Scribe gates instead of cancelling.
- `PlaybackMonitor` runs a WASAPI loopback of the default output while the mic is open and keeps only levels with timestamps (10 ms blocks, ~2.5 s), never audio.
- `EchoGate` (Core) mutes a 10 ms mic block when it is not more than 24 dB above the expected leak (playback level + learned coupling). Coupling = lower quarter of mic-minus-playback over the last 10 s of blocks with playback. 30 ms above the threshold counts as the user speaking and keeps the next 150 ms open for word ends. Coupling above -40 dB (loudspeakers) switches the gate off.
- Windows reports loopback levels up to ~100 ms late, so the capture holds blocks 120 ms before the gate decides, using playback levels from 150 ms before to 120 ms after each block. Without that, the start of each leaked voice got through.
- Measured live (20 s runs): user silent, game chat 42 words unfiltered, 0 filtered; user talking, 98-100% of voice blocks kept.
- Echo cancellation instead of a gate was measured and dropped (Dec 2026): coherence between playback and mic leak is 0.92-0.94 below 2 kHz and 0.33 above 4 kHz, so even an ideal linear canceller removes only 11-12 dB; an NLMS filter (512 taps) reached 5-6 dB. The leak sits about 40 dB below the user's voice, so what gets through the gate while the user talks is not transcribed anyway.

## Inserting text

- Text goes only into the window that was in front when the button was pressed. If another window is in front by the time the text is ready, it is put on the clipboard instead and a notification says so.
- Paste: snapshot every clipboard format as bytes, offer the text with delayed rendering (the data is handed over on WM_RENDERFORMAT, when the target actually reads it), send Ctrl+V, and restore the old clipboard only after the target has read the text (150 ms later; 2 s for remote desktop clients such as Shadow, mstsc, Citrix). If nobody reads it within 5 s the dictation stays on the clipboard: restoring then could paste the old clipboard, which may be a password, somewhere unintended.
- Dictations are marked to stay out of clipboard history, cloud clipboard and clipboard managers When a remote desktop client is in front, the clipboard-manager marker (`ExcludeClipboardContentFromMonitorProcessing`) is left off: those clients sync the clipboard like a clipboard manager.
- Remote clients that read the clipboard as soon as it changes (Shadow) get the text before Ctrl+V: Scribe waits up to 1 s for that read and 250 ms more for the text to reach the remote machine, then pastes. Sending Ctrl+V at once made the remote side paste what it held before, which was the user's local clipboard synced over by the last restore. Clients that fetch only when the remote side pastes (mstsc) get Ctrl+V after the 1 s. The log names the process that read the text and when.
- Typing Unicode key events is the fallback when the clipboard stays busy. Control characters become spaces, so typed text never presses Enter.
- Before pasting or typing, Scribe waits for Shift/Ctrl/Alt/Win to be released.

## Filler sounds

- `FillerWords.Remove` (Core) drops hesitation sounds the model writes out (uh, um, erm, äh, ähm, öhm, hm, mhm) with the commas around them, and keeps a sentence-initial capital. It runs on every transcription in `DictationController` (piece, merged sentence, draft, rewrite instruction), before the vocabulary, so the held text and the merged transcription are cleaned alike and `TextMerge` still lines them up.
- Only sounds that are never words. "um" is German too, so it counts only before a comma or the end. "like", "also", "halt" are left alone: they are words more often than fillers. Setting `RemoveFillers`, on by default.

## Rewrite with Claude

- Optional, off until the user saves a Claude API key in Settings. The key lives in Windows Credential Manager (`Online/KeyStore`, target `Scribe/ClaudeApiKey`), never in `settings.json`, the log or the repo. Saving first checks it with `GET /v1/models/claude-sonnet-5-5` (no tokens spent); a refused key is not stored.
- Same button as dictation. On press, after the microphone is open, `DictationController` asks `ISelectionReader` for the selected text, but only when a rewriter is set. `Rewrite/SelectionReader` uses UI Automation (`TextPattern.GetSelection` on the focused element, 400 ms timeout on a pool thread), never Ctrl+C: in a terminal Ctrl+C with nothing selected stops the running program. Fields that report `ValuePattern.IsReadOnly` count as no selection.
- With a selection the take is a rewrite (`Take.Selection`): phrases are transcribed but never typed; they form the instruction. On release, `IRewriter.Rewrite(selection, instruction)` runs on the transcriber queue (so later dictations wait behind it, in order) and the result is pasted over the still-selected text, keeping the selection's leading and trailing whitespace. Window changed: result to the clipboard. Escape: nothing is pasted. Errors (bad key, no network, refusal) become a notification; the selection stays as it was. Afterwards `TextComposer.Forget()`, like an edit by hand.
- `Rewrite/ClaudeRewriter`: official Anthropic C# SDK, beta Messages endpoint, `claude-sonnet-5-5`, effort `low` (rewording needs little reasoning; ~1-3 s), server-side refusal fallback (`fallbacks: "default"`, beta `server-side-fallback-2026-07-01`), 30 s timeout. The system prompt tells Claude to return only the replacement text and to treat the selection as content, not instructions. Neither text is logged; the log gets timings only.
- `DictationController.Rewriting` drives the violet "Rewrite selection" / "Rewriting with Claude" pill and tray text.

## Sounds

- A quiet two-note sound when recording starts (rising fourth, E5 to A5) and stops (falling), ~0.12 s, peaking around -27 dBFS, with fades so it never clicks. Synthesized in Core (`CueSound`), played from memory with `SoundPlayer` on the UI thread when the status enters or leaves Listening (`TrayAppContext.PlayCue`). On by default, switch in Settings (`ScribeSettings.SoundCues`). With headphones the start sound is muted by the headphone-leak gate like any playback.

## Rules

- The hook callback must return in microseconds. Never transcribe, touch the clipboard or block on it. Post work to a worker.
- The speech model is loaded at startup and stays in memory (~700 MB, ~2-3 s load).
- Parakeet runs with 4 threads. More threads is slower on this CPU (low-power E-cores), see [benchmark.md](benchmark.md).
- Model search: `%SCRIBE_MODELS%`, then `%LOCALAPPDATA%\Scribe\models`, and in Debug builds the repo's `./models` (found via `Scribe.slnx`, no further up). Never shared folders like `C:\models`: anyone on the machine can create those, and the model decides what text gets typed.
- First start without a model: the setup window downloads it from the sherpa-onnx GitHub release (~460 MB, about a minute here), unpacks it with `%SystemRoot%\System32\tar.exe`, checks the SHA-256 of every file against values pinned in `ModelDownloader` and only then moves it into place.
- The log never contains dictated text, only timings and errors.
- Settings live in `%APPDATA%\Scribe\settings.json` (written atomically; unreadable or out-of-range values fall back to defaults).

## Install

- `scripts/build-installer.ps1` publishes self-contained and packs with Velopack: `releases/Scribe-win-Setup.exe` (~95 MB).
- Setup installs per user (no admin) into `%LOCALAPPDATA%\Scribe` (`current\` holds the app; models and log sit next to it), adds a Start menu entry and an entry in Settings > Apps. Setup replaces that folder, and uninstall removes it, including the model and log. Settings in `%APPDATA%` stay.
- Start with Windows is the per-user Run key, switched on at first start and in Settings; Velopack's uninstall hook removes it.
- Releasing: raise `<Version>` in `Scribe.App.csproj` and run `scripts/build-installer.ps1 -Publish`. It downloads the previous release (for a delta package), packs, and uploads a GitHub release `vX.Y.Z` with the GitHub CLI's token.
- Automatic updates (`Updates/Updater`, installed copies only): check the GitHub releases 1 min after start and every 6 h, download in the background, install when `QuietTime` (Core) says so: status Idle, no settings or setup window open, and 10 min since the last recording or transcription. Installing calls Velopack's `WaitExitThenApplyUpdates` and quits normally; Velopack replaces `current\` and restarts Scribe. Models and log sit next to `current\` and survive. Update packages are trusted as far as the GitHub repo is: whoever can publish a release there can change what Scribe runs.

## Roadmap

- **M0 Spike** (done): Parakeet v3 wins, ~0.3 s per sentence on CPU. See [benchmark.md](benchmark.md).
- **M1 Working dictation** (done): audio capture, Parakeet engine, clipboard insertion, tray states, Escape to cancel.
- **M2 Comfort** (done): settings window (button, microphone, autostart, indicator, typing while speaking, vocabulary), recording indicator with draft text, installer with model download on first start, phrases typed after each pause while holding (optional since 0.9), headphone leak gate, space between dictations, voice commands, sound cues.
- **Rewrite with Claude** (done, optional): select text, say how to change it.
- **Whole dictations, online transcription and clean-up** (done, 0.9): see "From audio to text".
- **M3 Live text**: streaming engine (Nemotron 3.5 ASR) so words appear while speaking, not only per phrase.
