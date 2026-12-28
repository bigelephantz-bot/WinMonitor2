using System.Globalization;
using WinMonitor.Localization;

namespace WinMonitor.Core;

/// <summary>
/// Start or end of a suspected power-supply limit. The two power readings are evidence for the log
/// only; they are missing without elevation and never take part in the decision.
/// </summary>
internal readonly record struct PowerLimitEvent(
    bool Started,
    double Performance,
    double Busy,
    double FrequencyGhz,
    float? CpuPowerWatts,
    float? ChargePowerWatts) // negative while the battery drains although the charger is connected
{
    /// <summary>The readings in the interface language, for the event list.</summary>
    public string Describe()
    {
        string text = Loc.F("power_limit.evidence", FrequencyGhz.ToString("0.0", CultureInfo.CurrentCulture),
            Performance.ToString("0", CultureInfo.CurrentCulture), Busy.ToString("0", CultureInfo.CurrentCulture));
        if (CpuPowerWatts is { } cpu)
            text += Loc.F("power_limit.cpu_power", cpu.ToString("0.0", CultureInfo.CurrentCulture));
        if (ChargePowerWatts is { } charge)
            text += Loc.F("power_limit.charge_power", charge.ToString("0.0", CultureInfo.CurrentCulture));
        return text;
    }

    /// <summary>The same readings for winmonitor.log, which is English and culture-invariant.</summary>
    public string ToLogText()
    {
        string text = string.Create(CultureInfo.InvariantCulture,
            $"Possible power-supply limit {(Started ? "started" : "ended")}: {FrequencyGhz:0.0} GHz, perf {Performance:0}%, busy {Busy:0}%");
        if (CpuPowerWatts is { } cpu) text += string.Create(CultureInfo.InvariantCulture, $", CPU {cpu:0.0} W");
        if (ChargePowerWatts is { } charge) text += string.Create(CultureInfo.InvariantCulture, $", charging {charge:0.0} W");
        return text;
    }
}

/// <summary>
/// Feeds <see cref="PowerLimitDetector"/> once per polling tick and owns the counters behind it. They
/// are read only on external power, the one state in which a limit can be suspected, so the
/// feature costs nothing on battery. The polling thread owns everything here except
/// <see cref="NotifyPowerSourceChanged"/>.
/// </summary>
internal sealed class PowerLimitMonitor : IDisposable
{
    private readonly Func<long> _clock;
    private readonly Func<PowerSource> _readPowerSource;
    private readonly Func<ICpuPerformanceCounters?> _openCounters;
    private readonly PowerLimitDetector _detector = new();

    private ICpuPerformanceCounters? _counters;
    private bool _openAttempted;
    private double _baseFrequencyGhz;
    private int _powerSourceChanged; // Interlocked: set by the power event, consumed by the next tick

    public PowerLimitMonitor(Func<long>? clock = null, Func<PowerSource>? readPowerSource = null,
        Func<ICpuPerformanceCounters?>? openCounters = null)
    {
        _clock = clock ?? (static () => Environment.TickCount64);
        _readPowerSource = readPowerSource ?? ReadPowerSource;
        _openCounters = openCounters ?? (static () => CpuPerformanceCounters.TryOpen());
    }

    public double Performance => _detector.Performance;
    public double Busy => _detector.Busy;
    public double FrequencyGhz => _baseFrequencyGhz * _detector.Performance / 100;

    public PowerLimitTransition Poll(bool enabled, bool thermalLimit)
    {
        if (!enabled)
        {
            CloseCounters();
            return _detector.Stop() ? PowerLimitTransition.Ended : PowerLimitTransition.None;
        }

        // A charger that is pulled and plugged back in between two ticks looks connected both times.
        if (Interlocked.Exchange(ref _powerSourceChanged, 0) != 0 && _detector.Stop())
            return PowerLimitTransition.Ended;

        PowerSource source = _readPowerSource();
        CpuPerformanceReading? reading = source == PowerSource.External ? ReadCounters() : null;
        return _detector.Observe(_clock(), source, reading, thermalLimit);
    }

    /// <summary>After a sleep or a hardware rescan: older readings must not mix with later ones.</summary>
    public void Restart()
    {
        _detector.Restart();
        if (_counters is null) _openAttempted = false; // a good moment to try again
    }

    /// <summary>Any thread. The next <see cref="Poll"/> treats the charger as interrupted.</summary>
    public void NotifyPowerSourceChanged() => Interlocked.Exchange(ref _powerSourceChanged, 1);

    public void Dispose() => CloseCounters();

    private CpuPerformanceReading? ReadCounters()
    {
        if (_counters is not null)
            return _counters.TryRead(out CpuPerformanceReading reading) ? reading : null;
        if (_openAttempted) return null;

        _openAttempted = true;
        _counters = _openCounters();
        if (_counters is not null) _baseFrequencyGhz = _counters.BaseFrequencyGhz;
        return null; // the averages exist from the next tick on
    }

    private void CloseCounters()
    {
        _counters?.Dispose();
        _counters = null;
        _openAttempted = false;
    }

    private static PowerSource ReadPowerSource()
    {
        PowerStatus status = SystemInformation.PowerStatus;
        // The advice is to unplug the charger. Without a battery that switches the computer off.
        if ((status.BatteryChargeStatus & BatteryChargeStatus.NoSystemBattery) != 0) return PowerSource.Unknown;
        return status.PowerLineStatus switch
        {
            PowerLineStatus.Online => PowerSource.External,
            PowerLineStatus.Offline => PowerSource.Battery,
            _ => PowerSource.Unknown,
        };
    }
}
