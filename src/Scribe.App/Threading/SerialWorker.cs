using System.Collections.Concurrent;
using Scribe.App.Diagnostics;
using Scribe.Core.Pipeline;

namespace Scribe.App.Threading;

/// <summary>
/// One background thread that runs posted jobs in order. <see cref="Post"/> never blocks
/// (lock-free enqueue plus an event signal), so hook callbacks may call it.
/// </summary>
internal sealed class SerialWorker : IWorkQueue, IDisposable
{
    private readonly ConcurrentQueue<Action> _jobs = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private volatile bool _stopping;

    public SerialWorker(string name)
    {
        _thread = new Thread(Run) { Name = name, IsBackground = true };
        _thread.Start();
    }

    public void Post(Action job)
    {
        _jobs.Enqueue(job);
        _signal.Set();
    }

    private void Run()
    {
        while (!_stopping)
        {
            _signal.WaitOne();
            while (!_stopping && _jobs.TryDequeue(out var job))
            {
                try
                {
                    job();
                }
                catch (Exception e)
                {
                    Log.Error($"Unhandled error on {_thread.Name}", e);
                }
            }
        }
    }

    /// <summary>
    /// Waits until every job posted so far has run (or the timeout passes). Used on exit so a
    /// dictation in flight still gets pasted and the user's clipboard restored.
    /// </summary>
    public bool Drain(TimeSpan timeout)
    {
        // Not disposed: on a timeout the marker job still runs later and sets it.
        var done = new ManualResetEventSlim(false);
        Post(done.Set);
        return done.Wait(timeout);
    }

    public void Dispose()
    {
        _stopping = true;
        _signal.Set();
        _thread.Join(TimeSpan.FromSeconds(2));
        _signal.Dispose();
    }
}
