namespace Scribe.Core.Pipeline;

/// <summary>Microphone capture. Delivers 16 kHz mono float samples in [-1, 1].</summary>
public interface IAudioCapture
{
    /// <summary>Starts capturing. Must return quickly: the user is already speaking.</summary>
    void Start();

    /// <summary>
    /// Stops capturing and returns the audio recorded since <see cref="Start"/>, minus what was
    /// already handed out through <see cref="Phrase"/>.
    /// </summary>
    float[] Stop();

    /// <summary>Stops capturing and discards the audio.</summary>
    void Discard();

    /// <summary>
    /// A copy of the audio recorded since the last <see cref="Phrase"/> (or the start), while
    /// recording, for a preview. Empty when not recording.
    /// </summary>
    float[] Peek();

    /// <summary>
    /// Raised on the capture thread while recording, each time the speaker pauses, with the audio
    /// since the previous phrase. Never raised once <see cref="Stop"/> or <see cref="Discard"/> has returned.
    /// </summary>
    event Action<float[]>? Phrase;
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

/// <summary>Runs posted jobs one at a time, in order, off the caller's thread.</summary>
public interface IWorkQueue
{
    void Post(Action job);
}
