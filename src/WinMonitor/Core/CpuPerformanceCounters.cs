using System.Globalization;
using System.Runtime.InteropServices;

namespace WinMonitor.Core;

internal interface ICpuPerformanceCounters : IDisposable
{
    /// <summary>The frequency that 100 % <see cref="CpuPerformanceReading.Performance"/> stands for.</summary>
    double BaseFrequencyGhz { get; }

    /// <summary>Averages since the previous call. Returns false when Windows has no valid value.</summary>
    bool TryRead(out CpuPerformanceReading reading);
}

/// <summary>
/// Reads the Windows "Processor Information" counters through PDH. They need no driver and no
/// elevation, and a read costs about 1 ms and allocates nothing. Opening them makes PDH load the
/// counter name tables: about half a second and 6 MiB that stay with the process. So never open
/// them on the UI thread, and only when they are really needed.
/// </summary>
internal sealed class CpuPerformanceCounters : ICpuPerformanceCounters
{
    // Performance goes above 100 while the CPU boosts; without NOCAP100 PDH would cut it off.
    private const uint FormatDoubleUncapped = 0x00000200 | 0x00008000;
    private const int ProcessorInformation = 11;

    private nint _query;
    private nint _performance;
    private nint _busy;
    private nint _limit;
    private bool _failureLogged;

    public double BaseFrequencyGhz { get; private set; }

    private CpuPerformanceCounters() { }

    public static CpuPerformanceCounters? TryOpen() => TryOpen("Processor Information");

    internal static CpuPerformanceCounters? TryOpen(string counterSet)
    {
        var counters = new CpuPerformanceCounters();
        try
        {
            uint status = counters.Open(counterSet);
            if (status == 0) return counters;
            Diag.Log("power", "CPU performance counters unavailable (0x"
                + status.ToString("X8", CultureInfo.InvariantCulture) + "); power-limit detection is off");
        }
        catch (Exception ex)
        {
            Diag.Log("power", "CPU performance counters unavailable; power-limit detection is off", ex);
        }
        counters.Dispose();
        return null;
    }

    private uint Open(string counterSet)
    {
        uint status = ReadBaseFrequency(out uint megahertz);
        if (status != 0) return status;
        BaseFrequencyGhz = megahertz / 1000d;

        status = PdhOpenQueryW(null, 0, out _query);
        // English paths work on every display language only through this function.
        if (status == 0) status = PdhAddEnglishCounterW(_query, $@"\{counterSet}(_Total)\% Processor Performance", 0, out _performance);
        if (status == 0) status = PdhAddEnglishCounterW(_query, $@"\{counterSet}(_Total)\% Processor Time", 0, out _busy);
        if (status == 0) status = PdhAddEnglishCounterW(_query, $@"\{counterSet}(_Total)\% Performance Limit", 0, out _limit);
        // Rates compare two collections; this is the first one.
        if (status == 0) status = PdhCollectQueryData(_query);
        return status;
    }

    public bool TryRead(out CpuPerformanceReading reading)
    {
        reading = default;
        uint status = PdhCollectQueryData(_query);
        double performance = 0, busy = 0, limit = 0;
        if (status == 0) status = Value(_performance, out performance);
        if (status == 0) status = Value(_busy, out busy);
        if (status == 0) status = Value(_limit, out limit);
        // Some virtual machines report 0 for a CPU that is clearly running: that is "unknown".
        if (status == 0 && performance > 0)
        {
            reading = new CpuPerformanceReading(performance, busy, limit);
            return true;
        }

        if (!_failureLogged)
        {
            _failureLogged = true;
            Diag.Log("power", "CPU performance counters returned no value (0x"
                + status.ToString("X8", CultureInfo.InvariantCulture) + ")");
        }
        return false;
    }

    public void Dispose()
    {
        if (_query == 0) return;
        _ = PdhCloseQuery(_query);
        _query = 0;
    }

    private static uint Value(nint counter, out double value)
    {
        uint status = PdhGetFormattedCounterValue(counter, FormatDoubleUncapped, 0, out CounterValue formatted);
        value = formatted.Value;
        return status;
    }

    /// <summary>
    /// The nominal frequency. The "Processor Frequency" counter is not that: it follows the current
    /// clock. The registry's "~MHz" is not that either: it is the time-stamp counter's rate.
    /// </summary>
    private static uint ReadBaseFrequency(out uint megahertz)
    {
        // The call needs room for every installed logical processor, while ProcessorCount covers only
        // those this process may use. A larger buffer is accepted.
        var processors = new ProcessorPowerInformation[Math.Max(64, Environment.ProcessorCount)];
        uint status = CallNtPowerInformation(ProcessorInformation, 0, 0, processors,
            (uint)(processors.Length * Marshal.SizeOf<ProcessorPowerInformation>()));
        megahertz = processors[0].MaxMhz;
        return status == 0 && megahertz == 0 ? uint.MaxValue : status;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct CounterValue
    {
        [FieldOffset(8)] public double Value; // offset 0 holds the counter's own status
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation
    {
        public uint Number, MaxMhz, CurrentMhz, MhzLimit, MaxIdleState, CurrentIdleState;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, nuint userData, out nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nuint userData, out nint counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, nint type, out CounterValue value);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(nint query);

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, nint input, uint inputSize,
        [Out] ProcessorPowerInformation[] output, uint outputSize);
}
