using System.Windows.Automation;
using Scribe.Core.Pipeline;

namespace Scribe.App.Rewrite;

/// <summary>
/// Reads the selected text of the focused control through UI Automation (TextPattern), so the
/// clipboard and the keyboard stay untouched: no Ctrl+C, which would stop a program in a terminal.
/// Apps that do not report a selection count as "nothing selected", and so do fields that say they
/// are read-only, where pasting the result could not replace it. Called on the control thread,
/// after the microphone is open; gives up after a short wait so a hanging app cannot hold it.
/// </summary>
internal sealed class SelectionReader : ISelectionReader
{
    private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(400);
    private const int MaxChars = 50_000;

    public string? SelectedText()
    {
        var read = Task.Run(Read);
        try
        {
            return read.Wait(Wait) ? read.Result : null;
        }
        catch (AggregateException)
        {
            return null;
        }
    }

    /// <summary>Loads UI Automation ahead of the first press (the first call takes a moment).</summary>
    public static void WarmUp() => Task.Run(() =>
    {
        try
        {
            _ = AutomationElement.FocusedElement;
        }
        catch (Exception)
        {
            // Nothing to prepare then; reading will just find no selection.
        }
    });

    private static string? Read()
    {
        try
        {
            var element = AutomationElement.FocusedElement;
            if (element is null) return null;
            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out object pattern)) return null;
            if (IsReadOnly(element)) return null;

            var ranges = ((TextPattern)pattern).GetSelection();
            string text = string.Concat(ranges.Select(r => r.GetText(MaxChars)));
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (Exception)
        {
            // ElementNotAvailable, COM errors from the target app: treat as no selection.
            return null;
        }
    }

    private static bool IsReadOnly(AutomationElement element)
    {
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object value))
            return ((ValuePattern)value).Current.IsReadOnly;
        // Without a value pattern (Word, rich text, web pages) there is no way to tell. If the text
        // turns out to be read-only, nothing takes the paste and the result stays on the clipboard.
        var type = element.Current.ControlType;
        return type != ControlType.Edit && type != ControlType.Document;
    }
}
