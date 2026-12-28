namespace WinMonitor.Core;

internal enum PowerSource
{
    Unknown,   // Windows cannot tell, or the computer has no battery
    Battery,
    External,
}

internal enum PowerLimitTransition { None, Started, Ended }

/// <summary>Whole-CPU averages since the previous reading, in percent.</summary>
internal readonly record struct CpuPerformanceReading(
    double Performance,        // of the base frequency; above 100 while boosting
    double Busy,
    double PerformanceLimit);  // below 100 while Windows itself asks for less

/// <summary>
/// Decides whether the CPU is probably being held back by too little external power: it stays busy
/// but runs at a fraction of its base frequency, and no other known cause explains that.
///
/// The case this exists for: an LG gram sometimes starts up with the CPU stuck near 0.6 GHz until the
/// charger is unplugged for a few seconds. Neither the thermal nor the PROCHOT bit is set then, so
/// the thermal-throttling sensor correctly stays off. The thresholds were checked against one
/// recorded occurrence on that laptop; the result is a suspicion and has to be worded as one.
///
/// Pure logic: time and readings come from the caller. Not thread-safe; the polling thread owns it.
/// </summary>
internal sealed class PowerLimitDetector
{
    internal const int WindowMs = 30_000;

    private const double StartPerformance = 45;
    private const double EndPerformance = 60; // well above the start, so the state cannot flutter
    private const double MinBusy = 50;        // an idle CPU is slow on purpose
    private const double Unlimited = 99.5;    // "100" after averaging over all logical processors

    // One slice per tick. The fastest poll interval is one second, so 30 are in use at most; the
    // rest is room for ticks that something woke early.
    private readonly Slice[] _slices = new Slice[128];
    private int _first;
    private int _count;

    private bool _collecting;
    private long _since;      // the slices cover the time from here to _last without a gap
    private long _last;
    private long _unexplained; // since when no other cause could explain a low frequency

    public bool Active { get; private set; }

    /// <summary>Averages over the most recent full window. They survive a restart on purpose: the
    /// end of an event reports the readings that led up to it.</summary>
    public double Performance { get; private set; }
    public double Busy { get; private set; }

    /// <param name="now">Milliseconds on a clock that keeps running while the computer sleeps.</param>
    /// <param name="reading">Null when the counters could not be read. Unknown neither starts nor
    /// ends anything.</param>
    /// <param name="thermalLimit">The existing thermal/PROCHOT state.</param>
    public PowerLimitTransition Observe(long now, PowerSource source, CpuPerformanceReading? reading, bool thermalLimit)
    {
        if (source == PowerSource.Battery)
            return Stop() ? PowerLimitTransition.Ended : PowerLimitTransition.None;
        if (source != PowerSource.External || reading is not { } current)
        {
            Restart();
            return PowerLimitTransition.None;
        }

        // The first reading reaches back to before the window, for example across a sleep, so it
        // only marks the start. The same applies after a pause as long as the window itself.
        if (!_collecting || now - _last >= WindowMs)
        {
            Restart();
            _collecting = true;
            _since = _unexplained = _last = now;
            return PowerLimitTransition.None;
        }

        Append(now, current);
        // The slow readings of a thermal throttle stay in the window after it ends. Counting them
        // would report a power problem right after every hot spell, so evidence starts over here.
        if (thermalLimit || current.PerformanceLimit < Unlimited) _unexplained = now;

        long from = now - WindowMs;
        if (_since > from) return PowerLimitTransition.None;
        Average(from);

        if (Active)
        {
            if (Performance < EndPerformance) return PowerLimitTransition.None;
            Active = false;
            return PowerLimitTransition.Ended;
        }
        if (_unexplained > from || Performance > StartPerformance || Busy < MinBusy)
            return PowerLimitTransition.None;
        Active = true;
        return PowerLimitTransition.Started;
    }

    /// <summary>Forgets the collected readings. The next full window starts from the next reading.</summary>
    public void Restart()
    {
        _collecting = false;
        _first = _count = 0;
    }

    /// <summary>Clears readings and state. Returns whether a suspected limit was active.</summary>
    public bool Stop()
    {
        bool wasActive = Active;
        Active = false;
        Restart();
        return wasActive;
    }

    private void Append(long now, in CpuPerformanceReading reading)
    {
        long start = _last;
        _last = now;
        while (_count > 0 && _slices[_first].End <= now - WindowMs) RemoveOldest();
        if (_count == _slices.Length)
        {
            // Out of room: shorten the covered time instead of averaging over a hole.
            _since = _slices[_first].End;
            RemoveOldest();
        }
        _slices[(_first + _count) % _slices.Length] = new Slice(start, now, reading.Performance, reading.Busy);
        _count++;
    }

    private void RemoveOldest()
    {
        _first = (_first + 1) % _slices.Length;
        _count--;
    }

    /// <summary>
    /// Each reading is an average over its own interval, so it counts by the time it covers. Ticks
    /// are not evenly spaced: a rescan or a wake-up shifts them.
    /// </summary>
    private void Average(long from)
    {
        double performance = 0, busy = 0;
        for (int i = 0; i < _count; i++)
        {
            ref readonly Slice slice = ref _slices[(_first + i) % _slices.Length];
            long covered = slice.End - Math.Max(slice.Start, from);
            performance += slice.Performance * covered;
            busy += slice.Busy * covered;
        }
        Performance = performance / WindowMs;
        Busy = busy / WindowMs;
    }

    private readonly record struct Slice(long Start, long End, double Performance, double Busy);
}
