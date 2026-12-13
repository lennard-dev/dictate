using Scribe.App.Diagnostics;
using Scribe.Core.Settings;
using Scribe.Core.Trigger;

namespace Scribe.App.Input;

/// <summary>
/// Owns the global mouse and keyboard hooks and the trigger state machine, on a dedicated
/// thread that does nothing but pump messages. Nothing else ever runs on this thread, so the
/// hook callbacks are always answered at once and Windows never drops the hooks for being slow.
/// <paramref name="onAction"/> runs inside a hook callback: it must only hand the action on.
/// Extra buttons (delete word, send) are swallowed (so a browser does not also go Forward) and
/// report each press, and each key repeat, to their action, which must also only hand on.
/// To change any button, dispose this and create a new one.
///
/// <see cref="BeginCapture"/> switches to "catch the next button" for the settings window:
/// the next side/middle mouse button or key pressed anywhere is reported and swallowed, and
/// the normal trigger is off until then.
/// </summary>
internal sealed class InputHookThread : IDisposable
{
    private const int VK_ESCAPE = 0x1B;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RMENU = 0xA5;
    private const int AltGrCtrlScanCode = 0x21D;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly TriggerBinding _binding;
    private readonly Action<TriggerAction> _onAction;
    private readonly (TriggerBinding Button, Action OnPress)[] _extras;
    private readonly TriggerStateMachine _trigger;
    private SynchronizationContext? _context;
    private Exception? _startError;

    // Hook thread only.
    private bool _triggerKeyDown;
    private bool _swallowEscapeUp;
    private Action<TriggerBinding?>? _capture;
    private int _capturedKey;
    private readonly bool[] _swallowKeyUp = new bool[256];
    private readonly bool[] _swallowButtonUp = new bool[4];

    public InputHookThread(TriggerBinding binding, Action<TriggerAction> onAction,
        IEnumerable<(TriggerBinding? Button, Action OnPress)>? extras = null)
    {
        _binding = binding;
        _onAction = onAction;
        _extras = (extras ?? [])
            .Where(e => e.Button is not null && e.Button != binding)
            .Select(e => (e.Button!, e.OnPress))
            .DistinctBy(e => e.Item1)
            .ToArray();
        _trigger = new TriggerStateMachine();

        _thread = new Thread(Run) { Name = "Scribe hooks", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait();
        if (_startError is not null)
            throw new InvalidOperationException("Could not install the input hooks", _startError);
    }

    /// <summary>
    /// Set from any thread: true while there is a recording or text still to be inserted.
    /// Escape is only swallowed then; otherwise it reaches the app as usual.
    /// </summary>
    public volatile bool Busy;

    /// <summary>Thread-safe: stop a recording that reached its maximum length.</summary>
    public void LimitReached() => _context?.Post(_ => Emit(_trigger.LimitReached()), null);

    /// <summary>Thread-safe: cancel like Escape does (e.g. when the session locks).</summary>
    public void Cancel() => _context?.Post(_ => CancelNow(), null);

    /// <summary>
    /// Thread-safe: report the next mouse side/middle button or key to <paramref name="onCaptured"/>
    /// (null when Escape was pressed). The callback runs inside a hook callback: only hand it on.
    /// </summary>
    public void BeginCapture(Action<TriggerBinding?> onCaptured) => _context?.Post(_ =>
    {
        if (_trigger.IsRecording) Emit(_trigger.Cancel());
        _capturedKey = 0;
        _capture = onCaptured;
    }, null);

    /// <summary>Thread-safe: stop catching and go back to the normal trigger.</summary>
    public void EndCapture() => _context?.Post(_ => _capture = null, null);

    private void Run()
    {
        LowLevelMouseHook? mouse = null;
        LowLevelKeyboardHook? keyboard = null;
        try
        {
            var context = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(context);
            _context = context;

            mouse = new LowLevelMouseHook(OnMouseButton);
            keyboard = new LowLevelKeyboardHook(OnKey);
        }
        catch (Exception e)
        {
            _startError = e;
            mouse?.Dispose();
            _ready.Set();
            return;
        }

        _ready.Set();
        Application.Run();

        keyboard.Dispose();
        mouse.Dispose();
    }

    // Inside the mouse hook callback: compare, update a flag, return.
    private bool OnMouseButton(int button, bool down)
    {
        if (_capture is { } report)
        {
            if (down)
            {
                _capture = null;
                _swallowButtonUp[button] = true;
                report(new TriggerBinding(TriggerKind.Mouse, button));
                return true;
            }
        }
        if (!down && _swallowButtonUp[button])
        {
            _swallowButtonUp[button] = false;
            return true;
        }

        if (Extra(TriggerKind.Mouse, button) is { } onPress)
        {
            if (down) onPress();
            return true;
        }

        if (_binding.Kind != TriggerKind.Mouse || button != _binding.Code)
            return false;

        Emit(down ? _trigger.ButtonDown() : _trigger.ButtonUp());
        return true;
    }

    // Inside the keyboard hook callback: compare, update a flag, return.
    private bool OnKey(int vk, int scanCode, bool down)
    {
        if (vk is < 0 or > 255) return false;

        // On layouts with AltGr (German and others), Right Alt arrives as a made-up Left Ctrl
        // (scan code 0x21D) followed by Right Alt. With Right Alt as the trigger, swallow that
        // Ctrl too: otherwise apps see Ctrl held during dictation and every paste waits for it.
        if (_capture is null && vk == VK_LCONTROL && scanCode == AltGrCtrlScanCode &&
            (IsRightAlt(_binding) || _extras.Any(e => IsRightAlt(e.Button))))
            return true;

        if (_capture is { } report)
        {
            if (down)
            {
                if (vk == VK_ESCAPE)
                {
                    _capture = null;
                    _swallowKeyUp[vk] = true;
                    report(null);
                    return true;
                }
                // Decide on the first release, so AltGr (a fake Left Ctrl, then Right Alt)
                // ends up as Right Alt.
                _capturedKey = vk;
                _swallowKeyUp[vk] = true;
                return true;
            }
            if (_capturedKey != 0)
            {
                int chosen = _capturedKey;
                _capture = null;
                _capturedKey = 0;
                report(TriggerBinding.Key(chosen));
            }
        }
        if (!down && _swallowKeyUp[vk])
        {
            _swallowKeyUp[vk] = false;
            return true;
        }

        if (Extra(TriggerKind.Key, vk) is { } onKey)
        {
            // Every key-down counts, so holding the delete key deletes word after word.
            if (down) onKey();
            return true;
        }

        if (_binding.Kind == TriggerKind.Key && vk == _binding.Code)
        {
            if (down)
            {
                // A held key repeats its key-down; only the first one counts.
                if (!_triggerKeyDown)
                {
                    _triggerKeyDown = true;
                    Emit(_trigger.ButtonDown());
                }
            }
            else
            {
                _triggerKeyDown = false;
                Emit(_trigger.ButtonUp());
            }
            return true;
        }

        if (vk == VK_ESCAPE)
        {
            if (down)
            {
                if (!_trigger.IsRecording && !Busy) return false;
                CancelNow();
                _swallowEscapeUp = true;
                return true;
            }
            if (_swallowEscapeUp)
            {
                _swallowEscapeUp = false;
                return true;
            }
        }
        return false;
    }

    // A loop over at most two entries: no allocation inside the hook callback.
    private Action? Extra(TriggerKind kind, int code)
    {
        foreach (var (button, onPress) in _extras)
        {
            if (button.Kind == kind && button.Code == code) return onPress;
        }
        return null;
    }

    private static bool IsRightAlt(TriggerBinding? binding) =>
        binding is { Kind: TriggerKind.Key, Code: VK_RMENU };

    private void CancelNow()
    {
        if (_trigger.IsRecording)
            Emit(_trigger.Cancel());
        else if (Busy)
            Emit(TriggerAction.Cancel); // drops text that is still being transcribed
    }

    private void Emit(TriggerAction action)
    {
        if (action != TriggerAction.None)
            _onAction(action);
    }

    public void Dispose()
    {
        if (_context is not null && _thread.IsAlive)
        {
            _context.Post(_ => Application.ExitThread(), null);
            if (!_thread.Join(TimeSpan.FromSeconds(2)))
                Log.Warn("Hook thread did not stop in time");
        }
        _ready.Dispose();
    }
}
