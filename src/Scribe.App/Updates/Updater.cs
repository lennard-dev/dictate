using Scribe.App.Diagnostics;
using Scribe.Core.Updates;
using Velopack;
using Velopack.Sources;

namespace Scribe.App.Updates;

/// <summary>
/// Automatic updates from the GitHub releases of the public repo. Checks a minute after start and
/// then every 6 hours, downloads in the background, and installs only when the user will not notice:
/// Scribe idle and nothing dictated for 10 minutes. Installing quits Scribe; Velopack swaps the app
/// folder (models and log sit outside it and stay) and starts the new version.
/// Only for installed copies: a run from the repo never updates itself. Lives on the UI thread.
/// </summary>
internal sealed class Updater : IDisposable
{
    private const string RepoUrl = "https://github.com/lennard-dev/dictate";
    private static readonly TimeSpan FirstCheck = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);
    private static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(10);

    private readonly SynchronizationContext _ui;
    private readonly Func<bool> _isIdle;
    private readonly Action _quit;
    private readonly UpdateManager? _manager;
    private readonly QuietTime _quiet = new(QuietFor, DateTime.UtcNow);
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 60_000 };
    private DateTime _nextCheck = DateTime.UtcNow + FirstCheck;
    private VelopackAsset? _ready;
    private bool _checking;

    public Updater(SynchronizationContext ui, Func<bool> isIdle, Action quit)
    {
        _ui = ui;
        _isIdle = isIdle;
        _quit = quit;
        try
        {
            var manager = new UpdateManager(new GithubSource(RepoUrl, accessToken: null, prerelease: false));
            if (!manager.IsInstalled) return;
            _manager = manager;
        }
        catch (Exception e)
        {
            Log.Warn($"Automatic updates are off: {e.Message}");
            return;
        }
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    /// <summary>Call when the user dictates or Scribe is busy: the quiet wait starts over.</summary>
    public void Activity() => _quiet.Activity(DateTime.UtcNow);

    private void Tick()
    {
        var now = DateTime.UtcNow;
        if (_ready is not null)
        {
            if (_quiet.IsQuiet(now, _isIdle())) Install(_ready);
            return;
        }
        if (_checking || now < _nextCheck) return;
        _checking = true;
        _nextCheck = now + CheckEvery;
        _ = CheckAsync();
    }

    private async Task CheckAsync()
    {
        VelopackAsset? ready = null;
        try
        {
            var info = await _manager!.CheckForUpdatesAsync().ConfigureAwait(false);
            if (info is not null)
            {
                var version = info.TargetFullRelease.Version;
                Log.Info($"Update {version} found, downloading");
                await _manager.DownloadUpdatesAsync(info).ConfigureAwait(false);
                Log.Info($"Update {version} downloaded; it installs after {QuietFor.TotalMinutes:0} quiet minutes");
                ready = info.TargetFullRelease;
            }
        }
        catch (Exception e)
        {
            Log.Warn($"Update check failed: {e.Message}");
        }
        finally
        {
            _ui.Post(_ =>
            {
                _checking = false;
                _ready ??= ready;
            }, null);
        }
    }

    private void Install(VelopackAsset release)
    {
        _timer.Stop();
        try
        {
            Log.Info($"Installing update {release.Version} and restarting");
            _manager!.WaitExitThenApplyUpdates(release, silent: true, restart: true, []);
        }
        catch (Exception e)
        {
            Log.Warn($"Installing the update failed: {e.Message}");
            return;
        }
        _quit();
    }

    public void Dispose() => _timer.Dispose();
}
