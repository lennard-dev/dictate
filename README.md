# Dictate

Local push-to-talk dictation for Windows. Click into any text field, hold your dictation button, speak, let go: the text appears as if you typed it. Works fully offline.

Windows 10/11, x64. German, English and 23 more European languages. No account, no cloud: the speech model runs on your CPU. Optionally, with your own API keys, Deepgram transcribes online and Claude cleans up what you said or rewrites selected text.

## Install

Download `Scribe-win-Setup.exe` from the [latest release](https://github.com/lennard-dev/dictate/releases/latest) and run it. It installs Dictate for your user without admin rights, adds it to the Start menu and to Settings > Apps, and starts it. The installer is not code-signed, so Windows SmartScreen may ask you to confirm ("More info" > "Run anyway").

On first start Dictate downloads its speech model (~460 MB, once) from GitHub and checks it. After that dictation works offline.

- **Updates** install themselves: Dictate checks the GitHub releases a few times a day, downloads a new version in the background and restarts into it after 10 minutes without dictation.
- **Uninstall:** Settings > Apps > Dictate > Uninstall (older installs show Scribe). This removes the app, the model and the log.

To build the installer yourself (needs the .NET 10 SDK): `./scripts/build-installer.ps1`, then run `releases\Scribe-win-Setup.exe`.

## Use

- **Hold** the dictation button while you speak and let go when you are done. The text is typed in one piece, because the speech model puts full stops in the right places only when it hears whole sentences. (Settings > "Type while I speak" types each phrase after a short pause instead.)
- **Escape**: cancels a recording, or text that is still being transcribed.
- While you hold the button, the pill at the bottom of the screen shows what Dictate has heard so far (grey).
- **Voice commands** (say them as their own sentence, with a short pause before and after): "neue Zeile" / "new line", "neuer Absatz" / "new paragraph", "Punkt", "Komma", "Fragezeichen", "Ausrufezeichen", "Doppelpunkt" (or the English names), and "lösch das" / "delete that" to remove the sentence before it or, on its own, the last text typed.
- A dictation right after another one in the same window starts with a space.
- **Delete-word button** (optional, set it in Settings, for example Mouse 5): each press deletes the word before the cursor, like Ctrl+Backspace, in any app. Holding a key repeats it. After that, the next dictation starts without a joining space and "lösch das" can no longer reach older text.
- **Send button** (optional, set it in Settings): presses Enter, but only after the text still being typed is in, so a chat message is never sent without its last sentence. With dictation, delete-word and send on three mouse buttons, you can chat with the mouse alone.
- Speech engine: NVIDIA Parakeet TDT 0.6B v3 via [sherpa-onnx](https://github.com/k2-fsa/sherpa-onnx), on CPU. 25 European languages including German and English, detected automatically, with punctuation and capitals.

**Transcribe online** (optional): with your own API key from [console.deepgram.com](https://console.deepgram.com), Dictate sends what you say to Deepgram Nova-3 (EU servers) while you speak, with the right-hand sides of "Your words" as spelling hints. The text is usually there a fraction of a second after you let go. If Deepgram cannot be reached, is too slow or understands nothing, the model on your computer transcribes the same recording, so nothing you said is lost. Dictate asks Deepgram not to use the audio for training.

**Clean up dictation with Claude** (optional, off by default): takes out repeats, filler words and corrections ("on Tuesday, no, Wednesday" becomes "on Wednesday") and fixes punctuation, without changing what you said. It sends the text of each dictation to Anthropic and adds about a second. If it fails, the text is typed as it was heard.

**Rewrite with Claude** (optional): select text, hold the dictation button and say what to change, for example "make it more formal and fix the typos" or "translate to English". Let go, and Claude Sonnet 5.5 rewrites the selection in place (about 1-3 s; the pill turns violet and says "Rewriting with Claude"). With nothing selected, the button dictates as usual. It needs your own API key from [console.anthropic.com](https://console.anthropic.com), entered in Settings. The selected text and your spoken instruction go to Anthropic. Without online transcription and clean-up, normal dictation never leaves your computer. The keys are kept in Windows Credential Manager, not in Dictate's files. Dictate finds the selection through Windows UI Automation, which most apps support (Word, Outlook, browsers, Notepad); in apps that don't report it, the button just dictates. If the selected text can't be edited, the result stays on the clipboard.

Click the tray icon for **Settings**:
- **Dictation button:** Mouse 4 by default. Click "Change", then press the button you want: a mouse side button, the middle button, or a key you don't type with (F13, Right Ctrl, Caps Lock...).
- **Delete-word button** and **Send button:** off by default. "Change" picks one the same way; "Off" turns it off. Each button does one thing: picking a button for one job takes it away from the other. A mouse button the gaming-mouse software sets to a media or browser key (Browser Stop, for example) works too.
- **Type while I speak:** off by default. On: each phrase is typed after a pause of about half a second, while you still hold the button. Not available with online transcription or clean-up.
- **Transcribe online with Deepgram:** paste your API key and press Save (Dictate checks it with half a second of silence). The switch turns it on and off; Remove deletes the key.
- **Clean up dictation with Claude:** needs the Claude API key below it.
- **Microphone:** the Windows default or a specific one.
- **Rewrite with Claude:** paste your API key and press Save (Dictate checks it with Anthropic first, without cost). Remove turns the feature off and deletes the key.
- **Leave out filler sounds** (on by default): drops "äh", "ähm", "uh", "um", "hmm" and the commas around them. "um" only counts before a comma or at the end of a sentence, because it is also a German word ("um 10 Uhr"). Real words such as "like" or "also" stay; if you want one gone anyway, add a vocabulary rule with nothing after the `=` (`like =`).
- **Your words:** corrections for names and terms the model gets wrong, one per line: `wrong = right` (for example `open ai = OpenAI`). They are applied to everything Dictate types.
- **Start with Windows**, the **recording indicator** (a small pill at the bottom of the screen while Dictate listens) and **sounds** (a quiet rising sound when recording starts, a falling one when it stops).

Tray icon: grey = loading, indigo = ready, red = listening, amber = transcribing, dark red with "!" = the model could not be loaded.

Game voice chat or videos in your headphones that leak into the mic are filtered out: while you hold the button, Dictate watches how loud Windows is playing (levels only, never the sound) and mutes mic audio that is no louder than that leak. Your own voice is much louder and passes. The log line "muted X s of headphone sound" shows it working. With loudspeakers instead of headphones the leak is as loud as a voice, so the filter switches itself off.

Text is pasted through the clipboard, which is put back afterwards. Dictations stay out of Windows clipboard history. If you switch to another window before the text is ready, Dictate does not paste it there; it leaves it on the clipboard and tells you.

Known limits:
- Windows running as administrator do not accept input from Scribe.
- Typing while speaking works per phrase, not word by word.
- When you switch languages from one sentence to the next without a pause, a sentence can get lost, locally and online.
- Recordings stop after 5 minutes.

Log (timings and errors, never the dictated text): `%LOCALAPPDATA%\Scribe\scribe.log`, or "Open log" in the tray menu or Settings.

## Develop

Needs the .NET 10 SDK.

```powershell
./scripts/download-models.ps1   # ~465 MB into ./models (or set SCRIBE_MODELS)
dotnet build
dotnet test
dotnet run --project src/Scribe.App
```

Only one Dictate runs at a time: quit the installed one (tray menu > Quit Dictate) before running from the repo.

## Docs

- [docs/research.md](docs/research.md): existing tools, models, Windows mechanics, sources
- [docs/architecture.md](docs/architecture.md): design, rules and roadmap
- [docs/benchmark.md](docs/benchmark.md): Parakeet vs Whisper on the test machine, an Intel Core Ultra 5 laptop (~0.3 s per sentence)

## License

MIT, see [LICENSE](LICENSE). The speech model is NVIDIA's Parakeet TDT 0.6B v3, licensed CC BY 4.0, downloaded on first start. Other components and their licenses: [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
