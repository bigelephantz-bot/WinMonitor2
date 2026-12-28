namespace WinMonitor.Core;

/// <summary>
/// Runs native calls on a dedicated thread so a driver call that never returns cannot pin the
/// caller.
///
/// PawnIO's user-mode library issues a synchronous IOCTL, and its pending path waits on the
/// request without a timeout. No managed mechanism can cancel a P/Invoke that is blocked in the
/// kernel: a Stopwatch measures it, a CancellationToken cannot reach it, and a Task wrapper only
/// moves which thread is stuck. The one thing that *is* achievable is deciding, from outside,
/// that the caller stops waiting — which is what this gate does.
///
/// The trade is explicit. On timeout the worker thread is still inside the native call and still
/// owns everything the delegate touched — the PawnIO handle, an EC mutex, whatever buffers were
/// passed in. None of that may be reclaimed, so the gate closes (<see cref="Wedged"/>) and every
/// later call fails fast instead of queueing behind a thread that may never come back. The owner is
/// expected to report its feature as unavailable and to leave the associated native objects alone.
/// That is the same rule <see cref="PollThreadHandle"/> applies at shutdown: leaking a handle is
/// recoverable, tearing one down under a live native call is not.
///
/// A timeout alone does not prove any of that. The app runs below normal priority when Windows
/// starts it, and on a fully loaded CPU the worker can simply get no processor time. A call that
/// had not started is therefore taken back and costs nothing but its result, and a call that does
/// return late opens the gate again.
/// </summary>
public sealed class NativeCallGate : IDisposable
{
    private const int WorkerExitJoinMs = 1000;

    private readonly object _sync = new();    // one caller at a time, held while it waits
    private readonly object _handoff = new(); // taking, withdrawing and finishing a request exclude each other
    private readonly ManualResetEventSlim _hasWork = new(false);
    private readonly ManualResetEventSlim _workDone = new(false);
    private readonly PollThreadHandle _worker = new();
    private readonly string _name;
    private readonly Action? _beforeTake;

    private Action? _work;                    // guarded by _handoff; null once the worker has taken it
    private volatile bool _wedged;            // written under _handoff
    private volatile bool _stopping;
    private bool _withdrawalLogged;
    private bool _disposed;

    /// <param name="name">Used for the worker thread name and diagnostic breadcrumbs.</param>
    public NativeCallGate(string name) : this(name, null) { }

    /// <param name="beforeTake">Regression checks delay the worker here, as a busy CPU would.</param>
    internal NativeCallGate(string name, Action? beforeTake)
    {
        _name = name;
        _beforeTake = beforeTake;
    }

    /// <summary>
    /// True while a call that exceeded its timeout is still running. The gate accepts no work, and
    /// whatever that call owns must be treated as in use.
    /// </summary>
    public bool Wedged => _wedged;

    /// <summary>
    /// Runs <paramref name="work"/> on the gate's thread and waits up to <paramref name="timeoutMs"/>.
    /// Returns false if the call did not finish in time. If the gate is <see cref="Wedged"/> then,
    /// the delegate is still running and nothing it touched may be released. Otherwise nothing is in
    /// use: usually it never started, but it may also have run and returned a moment too late.
    /// Exceptions thrown by the delegate are swallowed; report failure through the delegate's own
    /// state, not by throwing.
    /// </summary>
    public bool TryRun(Action work, int timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_sync)
        {
            if (_disposed || _wedged) return false;
            if (!EnsureWorkerLocked()) return false;

            lock (_handoff)
            {
                _workDone.Reset();
                _work = work;
            }
            _hasWork.Set();

            if (_workDone.Wait(Math.Max(0, timeoutMs))) return true;

            bool started;
            lock (_handoff)
            {
                if (_workDone.IsSet) return true; // it finished while this thread was waking up
                started = _work is null;
                _work = null;
                if (started) _wedged = true;
            }
            if (started)
                Diag.Log("native", _name + " did not return within " + timeoutMs
                    + " ms; gate closed and its native resources left in place");
            else if (!_withdrawalLogged)
            {
                // Once is enough: under a long load this can happen on every read.
                _withdrawalLogged = true;
                Diag.Log("native", _name + " got no processor time within " + timeoutMs + " ms; the call was skipped");
            }
            return false;
        }
    }

    private bool EnsureWorkerLocked()
    {
        if (_worker.IsRunning) return true;
        // A worker that was never observed leaving may still be inside a native call.
        if (_worker.Pending is not null) return false;
        // Normal priority, not the poll thread's BelowNormal: the caller is blocked on this thread
        // for the duration, so running it lower would be a self-inflicted priority inversion —
        // during startup, with the machine busy opening hardware, that showed up as real latency.
        return _worker.Start(Loop, "WinMonitor." + _name, ThreadPriority.Normal);
    }

    private void Loop()
    {
        while (true)
        {
            try { _hasWork.Wait(); } catch (ObjectDisposedException) { return; }
            // Reset before looking at anything it announces, so that neither a request nor a stop
            // that arrives from here on can be missed.
            try { _hasWork.Reset(); } catch (ObjectDisposedException) { return; }
            if (_stopping) return;
            _beforeTake?.Invoke();

            Action? work;
            lock (_handoff)
            {
                work = _work;
                _work = null;
            }
            if (work is null) continue; // withdrawn before it started

            try { work(); } catch { /* the caller reports failure from its own state */ }
            bool late;
            lock (_handoff)
            {
                late = _wedged;
                try { _workDone.Set(); } catch (ObjectDisposedException) { return; }
                _wedged = false;
            }
            if (late) Diag.Log("native", _name + " returned late; the gate is open again");
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _stopping = true;
            try { _hasWork.Set(); } catch (ObjectDisposedException) { }
        }

        // The events may only be disposed once the worker is known to be out of Loop; a wedged
        // worker still references them, so they are left to process exit instead.
        if (_worker.Join(WorkerExitJoinMs))
        {
            _hasWork.Dispose();
            _workDone.Dispose();
            return;
        }
        Diag.Log("native", _name + " worker did not exit; leaving its handles to process exit");
    }
}
