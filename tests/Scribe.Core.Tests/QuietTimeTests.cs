using Scribe.Core.Updates;

namespace Scribe.Core.Tests;

public class QuietTimeTests
{
    private static readonly DateTime T0 = new(2026, 12, 13, 3, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Ten = TimeSpan.FromMinutes(10);

    [Fact]
    public void Right_after_start_it_is_not_quiet_yet()
    {
        var quiet = new QuietTime(Ten, T0);

        Assert.False(quiet.IsQuiet(T0.AddMinutes(9), idle: true));
        Assert.True(quiet.IsQuiet(T0.AddMinutes(10), idle: true));
    }

    [Fact]
    public void Dictating_restarts_the_wait()
    {
        var quiet = new QuietTime(Ten, T0);

        quiet.Activity(T0.AddMinutes(8));

        Assert.False(quiet.IsQuiet(T0.AddMinutes(12), idle: true));
        Assert.True(quiet.IsQuiet(T0.AddMinutes(18), idle: true));
    }

    [Fact]
    public void Never_quiet_while_recording_or_typing()
    {
        var quiet = new QuietTime(Ten, T0);

        Assert.False(quiet.IsQuiet(T0.AddHours(5), idle: false));
    }
}
