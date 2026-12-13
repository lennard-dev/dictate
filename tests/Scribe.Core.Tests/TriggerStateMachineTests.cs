using Scribe.Core.Trigger;

namespace Scribe.Core.Tests;

public class TriggerStateMachineTests
{
    [Fact]
    public void Press_starts_recording_immediately()
    {
        var sm = new TriggerStateMachine();

        Assert.Equal(TriggerAction.StartRecording, sm.ButtonDown());
        Assert.True(sm.IsRecording);
    }

    [Fact]
    public void Release_stops_and_transcribes()
    {
        var sm = new TriggerStateMachine();
        sm.ButtonDown();

        Assert.Equal(TriggerAction.StopAndTranscribe, sm.ButtonUp());
        Assert.Equal(TriggerState.Idle, sm.State);
    }

    [Fact]
    public void Short_tap_also_stops_on_release()
    {
        // Push-to-talk only: there is no hands-free mode that a quick tap could switch on.
        var sm = new TriggerStateMachine();
        sm.ButtonDown();

        Assert.Equal(TriggerAction.StopAndTranscribe, sm.ButtonUp());
        Assert.False(sm.IsRecording);
    }

    [Fact]
    public void Next_press_starts_a_new_recording()
    {
        var sm = new TriggerStateMachine();
        sm.ButtonDown();
        sm.ButtonUp();

        Assert.Equal(TriggerAction.StartRecording, sm.ButtonDown());
    }

    [Fact]
    public void Auto_repeat_down_events_are_ignored_while_pressed()
    {
        var sm = new TriggerStateMachine();
        sm.ButtonDown();

        Assert.Equal(TriggerAction.None, sm.ButtonDown());
        Assert.Equal(TriggerAction.None, sm.ButtonDown());
        Assert.Equal(TriggerAction.StopAndTranscribe, sm.ButtonUp());
    }

    [Fact]
    public void Release_without_press_is_ignored()
    {
        var sm = new TriggerStateMachine();

        Assert.Equal(TriggerAction.None, sm.ButtonUp());
        Assert.Equal(TriggerState.Idle, sm.State);
    }

    [Fact]
    public void Cancel_while_held_swallows_the_release()
    {
        var sm = new TriggerStateMachine();
        sm.ButtonDown();

        Assert.Equal(TriggerAction.Cancel, sm.Cancel());
        Assert.Equal(TriggerAction.None, sm.ButtonUp());
        Assert.Equal(TriggerState.Idle, sm.State);
    }

    [Fact]
    public void Cancel_when_idle_does_nothing()
    {
        Assert.Equal(TriggerAction.None, new TriggerStateMachine().Cancel());
    }

    [Fact]
    public void Limit_reached_while_held_stops_and_swallows_the_later_release()
    {
        var sm = new TriggerStateMachine();
        sm.ButtonDown();

        Assert.Equal(TriggerAction.StopAndTranscribe, sm.LimitReached());
        Assert.False(sm.IsRecording);
        Assert.Equal(TriggerAction.None, sm.ButtonUp());
        Assert.Equal(TriggerState.Idle, sm.State);
    }

    [Fact]
    public void Press_while_waiting_for_the_release_does_not_start_recording()
    {
        var sm = new TriggerStateMachine();
        sm.ButtonDown();
        sm.Cancel();

        Assert.Equal(TriggerAction.None, sm.ButtonDown());
        Assert.False(sm.IsRecording);
    }

    [Fact]
    public void Limit_reached_when_not_recording_does_nothing()
    {
        Assert.Equal(TriggerAction.None, new TriggerStateMachine().LimitReached());
    }
}
