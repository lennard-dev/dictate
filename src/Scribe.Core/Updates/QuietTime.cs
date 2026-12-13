namespace Scribe.Core.Updates;

/// <summary>
/// Decides when a restart (to install an update) would not interrupt the user: Scribe is idle and
/// nothing was dictated for a while. Starting counts as activity. Not thread-safe: use from one thread.
/// </summary>
public sealed class QuietTime(TimeSpan wait, DateTime start)
{
    private DateTime _lastActivity = start;

    public void Activity(DateTime now) => _lastActivity = now;

    public bool IsQuiet(DateTime now, bool idle) => idle && now - _lastActivity >= wait;
}
