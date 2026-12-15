namespace Scribe.Core.Pipeline;

/// <summary>A stretch of recorded audio.</summary>
/// <param name="Samples">16 kHz mono in [-1, 1].</param>
/// <param name="HeardVoice">Whether the voice detector heard someone speak in it; null when there is no detector.</param>
public sealed record Recording(float[] Samples, bool? HeardVoice = null);

/// <summary>Microphone capture. Delivers 16 kHz mono float samples in [-1, 1].</summary>
public interface IAudioCapture
{
    /// <summary>Starts capturing. Must return quickly: the user is already speaking.</summary>
    void Start();

    /// <summary>
    /// Stops capturing and returns the audio recorded since <see cref="Start"/>, minus what was
    /// already handed out through <see cref="Phrase"/>.
    /// </summary>
    Recording Stop();

    /// <summary>Stops capturing and discards the audio.</summary>
    void Discard();

    /// <summary>
    /// A copy of the audio recorded since the last <see cref="Phrase"/> (or the start), while
    /// recording, for a preview. Empty when not recording.
    /// </summary>
    Recording Peek();

    /// <summary>
    /// Raised on the capture thread while recording, each time the speaker pauses, with the audio
    /// since the previous phrase. Never raised once <see cref="Stop"/> or <see cref="Discard"/> has returned.
    /// </summary>
    event Action<Recording>? Phrase;

    /// <summary>
    /// Raised with every block of audio as it is kept, in order and without gaps, for live
    /// transcription. The last blocks come before <see cref="Stop"/> returns. Handlers must not block.
    /// </summary>
    event Action<float[]>? Captured;
}

/// <summary>Offline (non-streaming) speech-to-text engine, loaded once and kept warm.</summary>
public interface ISpeechEngine : IDisposable
{
    string Name { get; }

    string Transcribe(float[] samples16kMono);
}

/// <summary>Puts text into whatever control currently has keyboard focus.</summary>
public interface ITextInjector
{
    /// <summary>Identifies the window that would receive text right now (0 = unknown).</summary>
    long CurrentTarget();

    void Insert(string text);

    /// <summary>Presses Backspace <paramref name="count"/> times in the focused control ("lösch das").</summary>
    void DeleteBack(int count);

    /// <summary>Presses Ctrl+Backspace in the focused control: deletes the word before the cursor.</summary>
    void DeleteWord();

    /// <summary>Presses Enter in the focused control (send button).</summary>
    void PressEnter();

    /// <summary>Leaves the text on the clipboard for the user to paste, when inserting is not safe.</summary>
    void CopyToClipboard(string text);
}

/// <summary>Reads the text selected in the focused control, without touching the clipboard.</summary>
public interface ISelectionReader
{
    /// <summary>The selected text, or null when nothing is selected or the app does not say. Returns quickly.</summary>
    string? SelectedText();
}

/// <summary>Rewrites text as a spoken instruction says (an online language model, only with the user's key).</summary>
public interface IRewriter
{
    /// <summary>The rewritten text. Throws when the service cannot be reached or refuses.</summary>
    string Rewrite(string selection, string instruction);
}

/// <summary>Online speech-to-text that listens along while the user speaks (only with the user's key).</summary>
public interface IOnlineRecognizer
{
    /// <summary>
    /// Starts listening to one recording. Returns at once; connecting happens in the background and
    /// audio sent meanwhile waits for it.
    /// </summary>
    IOnlineTranscription Start();
}

/// <summary>The online transcription of one recording. Disposing it early drops it.</summary>
public interface IOnlineTranscription : IDisposable
{
    /// <summary>Raised on any thread with everything understood so far; the end may still change.</summary>
    event Action<string>? Draft;

    /// <summary>True once the service cannot be used for this recording any more.</summary>
    bool Failed { get; }

    /// <summary>Hands over the next audio. Never blocks.</summary>
    void Send(float[] samples16kMono);

    /// <summary>No more audio follows. Never blocks.</summary>
    void Complete();

    /// <summary>Waits for the whole text after <see cref="Complete"/>. Throws when the service failed or is too slow.</summary>
    string Result();
}

/// <summary>Turns a raw dictation into what the speaker meant to write (an online language model, only with the user's key).</summary>
public interface ITextCleaner
{
    /// <summary>The text without repeats, fillers and self-corrections. Throws when the service cannot be reached or refuses.</summary>
    string Clean(string text);
}

/// <summary>Runs posted jobs one at a time, in order, off the caller's thread.</summary>
public interface IWorkQueue
{
    void Post(Action job);
}
