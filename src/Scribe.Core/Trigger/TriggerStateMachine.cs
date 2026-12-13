namespace Scribe.Core.Trigger;

/// <summary>What the dictation pipeline should do in response to a trigger event.</summary>
public enum TriggerAction
{
    None,
    StartRecording,
    StopAndTranscribe,
    Cancel,
}

public enum TriggerState
{
    Idle,
    /// <summary>Button is down and recording.</summary>
    Pressed,
    /// <summary>Recording ended while the button was still down (cancel or limit); swallow the release.</summary>
    AwaitingRelease,
}

/// <summary>
/// Push-to-talk: records while the button is held and transcribes on release.
/// Recording starts on the press itself, so the first word is never lost.
/// </summary>
public sealed class TriggerStateMachine
{
    public TriggerState State { get; private set; } = TriggerState.Idle;

    public bool IsRecording => State == TriggerState.Pressed;

    public TriggerAction ButtonDown()
    {
        if (State != TriggerState.Idle)
            return TriggerAction.None; // key auto-repeat, or still waiting for the release

        State = TriggerState.Pressed;
        return TriggerAction.StartRecording;
    }

    public TriggerAction ButtonUp()
    {
        var was = State;
        State = TriggerState.Idle;
        return was == TriggerState.Pressed ? TriggerAction.StopAndTranscribe : TriggerAction.None;
    }

    /// <summary>The recording hit its maximum length: stop and transcribe what we have.</summary>
    public TriggerAction LimitReached()
    {
        if (State != TriggerState.Pressed) return TriggerAction.None;
        State = TriggerState.AwaitingRelease;
        return TriggerAction.StopAndTranscribe;
    }

    /// <summary>Abort the current recording without inserting anything (e.g. Escape).</summary>
    public TriggerAction Cancel()
    {
        if (State != TriggerState.Pressed) return TriggerAction.None;
        State = TriggerState.AwaitingRelease;
        return TriggerAction.Cancel;
    }
}
