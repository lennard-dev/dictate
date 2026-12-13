using System.Media;
using Scribe.Core.Audio;

namespace Scribe.App.Audio;

/// <summary>
/// Plays the start and stop sounds from memory, asynchronously (PlaySound), on the default output.
/// Use on the UI thread; never from a hook callback.
/// </summary>
internal sealed class CuePlayer : IDisposable
{
    private const int SampleRate = 48000;

    private readonly SoundPlayer _start = Load(CueSound.Start(SampleRate));
    private readonly SoundPlayer _stop = Load(CueSound.Stop(SampleRate));

    public void PlayStart() => Play(_start);

    public void PlayStop() => Play(_stop);

    private static SoundPlayer Load(float[] samples)
    {
        var player = new SoundPlayer(new MemoryStream(CueSound.ToWav(samples, SampleRate)));
        player.Load();
        return player;
    }

    private static void Play(SoundPlayer player)
    {
        try
        {
            player.Play();
        }
        catch (Exception)
        {
            // No output device: a missing cue is not worth a message.
        }
    }

    public void Dispose()
    {
        _start.Dispose();
        _stop.Dispose();
    }
}
