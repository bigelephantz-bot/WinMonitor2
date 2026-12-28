using System.Globalization;
using System.Reflection;
using System.Text.Json;
using LibreHardwareMonitor.Hardware;
using WinMonitor.Config;
using WinMonitor.Core;
using WinMonitor.Localization;

namespace WinMonitor.Tests;

/// <summary>Detection of a CPU that is probably held back by too little charger power.</summary>
internal static class PowerLimitTests
{
    // Recorded on the LG gram 16T90R on 2026-12-28 as "time performance%/busy%".
    private const string HeldBack =
        "10:45:26 27/83, 10:45:32 26/89, 10:45:38 27/73, 10:45:44 27/71, 10:45:50 28/74, 10:45:56 36/55, "
        + "10:46:03 25/91, 10:46:09 33/65, 10:46:15 26/100, 10:46:21 33/72, 10:46:27 30/62, 10:46:33 28/78, 10:46:39 31/65";
    private const string Unplugged = "10:46:46 22/35, 10:46:52 44/53, 10:46:58 67/35, 10:47:03 74/37, 10:47:09 67/30";
    private const string PluggedBackIn =
        "10:49:25 98/76, 10:49:27 101/65, 10:49:30 94/60, 10:49:33 94/68, 10:49:36 95/74, 10:49:38 88/85, "
        + "10:49:41 101/71, 10:49:44 96/75, 10:49:46 102/65, 10:49:49 94/73, 10:49:53 47/76, 10:49:56 71/65";

    private static readonly CpuPerformanceReading Slow = new(28, 75, 100);
    private static readonly CpuPerformanceReading Fast = new(110, 75, 100);

    public static void RecordedSlowdownIsReportedOnce()
    {
        var detector = new PowerLimitDetector();
        var changes = new List<string>();
        void Feed(string recording, PowerSource source)
        {
            foreach ((long time, CpuPerformanceReading reading) in Parse(recording))
            {
                PowerLimitTransition change = detector.Observe(time, source, reading, thermalLimit: false);
                if (change != PowerLimitTransition.None)
                    changes.Add(TimeSpan.FromMilliseconds(time) + " " + change);
            }
        }

        Feed(HeldBack, PowerSource.External);
        Check.True(detector.Performance is > 25 and < 35 && detector.Busy is > 65 and < 85,
            "The event should quote the averages of the slow phase.");
        Feed(Unplugged, PowerSource.Battery);
        Feed(PluggedBackIn, PowerSource.External);

        Check.Sequence(new[] { "10:45:56 Started", "10:46:46 Ended" }, changes.ToArray(),
            "The recording should be reported once after 30 seconds and end on the first tick on battery.");
    }

    public static void KnownCausesAreNotReported()
    {
        AssertSilent("a slow but mostly idle CPU", Slow with { Busy = 49.9 });
        AssertSilent("a CPU that is only a little slow", Slow with { Performance = 45.1 });
        AssertSilent("a limit set by the Windows power plan", Slow with { PerformanceLimit = 99 });
        AssertSilent("a thermal or PROCHOT limit", Slow, thermalLimit: true);
        AssertSilent("running on battery", Slow, PowerSource.Battery);
        AssertSilent("an unknown power source", Slow, PowerSource.Unknown);
        AssertSilent("unreadable counters", null);

        // The thresholds themselves are inclusive, and a computed 100 % is rarely exactly 100.
        var detector = new PowerLimitDetector();
        Expect(PowerLimitTransition.Started,
            Run(detector, 0, 40, new CpuPerformanceReading(45, 50, 99.97)),
            "45 % speed at 50 % load without any limit is the documented edge of the condition.");
    }

    /// <summary>
    /// The readings of a hot spell are still in the window when it ends. They must not be reported as
    /// a power problem a moment later.
    /// </summary>
    public static void EvidenceStartsOverAfterAKnownCause()
    {
        var detector = new PowerLimitDetector();
        Run(detector, 0, 60, Slow, thermalLimit: true);
        Expect(PowerLimitTransition.None, Run(detector, 61, 89, Slow),
            "Less than 30 seconds after the heat there is no evidence for another cause.");
        Expect(PowerLimitTransition.Started, Run(detector, 90, 92, Slow),
            "A slowdown that outlasts the heat by 30 seconds needs another explanation.");
    }

    public static void StateHoldsUntilSpeedReturns()
    {
        var detector = new PowerLimitDetector();
        Expect(PowerLimitTransition.Started, Run(detector, 0, 30, Slow), "The slowdown should be found.");
        Expect(PowerLimitTransition.None, Run(detector, 31, 300, Slow), "It must be reported only once.");
        Expect(PowerLimitTransition.None, Run(detector, 301, 400, new CpuPerformanceReading(40, 3, 100)),
            "Less load proves nothing while the CPU is still slow.");
        Expect(PowerLimitTransition.None, Run(detector, 401, 500, null),
            "Unreadable counters must not end it either.");
        Check.True(detector.Active, "The state should still be active.");

        // Heat and a power plan are reasons not to start. They are no reason to keep a warning
        // about a CPU that is demonstrably fast again.
        Expect(PowerLimitTransition.Ended,
            Run(detector, 501, 540, new CpuPerformanceReading(60, 80, 90), thermalLimit: true),
            "An average of 60 % ends it.");
        Check.True(!detector.Active, "The state should be cleared.");

        // Unplugging shortly after a resume: the window is not full again, so the end has to quote
        // the last complete average and not one that is diluted by missing seconds.
        var resumed = new PowerLimitDetector();
        Run(resumed, 0, 30, Slow);
        resumed.Restart();
        Run(resumed, 31, 41, Slow);
        Expect(PowerLimitTransition.Ended, resumed.Observe(42_000, PowerSource.Battery, null, false),
            "Unplugging ends it at any time.");
        Check.True(Math.Abs(resumed.Performance - 28) < 0.001 && Math.Abs(resumed.Busy - 75) < 0.001,
            "The quoted averages must come from a complete window.");
    }

    public static void InterruptionsRestartTheWindow()
    {
        var interruptions = new (string Name, Action<PowerLimitDetector> Apply)[]
        {
            ("a rescan or resume", d => d.Restart()),
            ("unreadable counters", d => d.Observe(29_500, PowerSource.External, null, false)),
            ("a moment on battery", d => d.Observe(29_500, PowerSource.Battery, Slow, false)),
        };
        foreach ((string name, Action<PowerLimitDetector> apply) in interruptions)
        {
            var detector = new PowerLimitDetector();
            Run(detector, 0, 29, Slow);
            apply(detector);
            Expect(PowerLimitTransition.None, Run(detector, 30, 59, Slow),
                "Readings from before " + name + " must not count.");
            Expect(PowerLimitTransition.Started, Run(detector, 60, 61, Slow),
                "Thirty seconds after " + name + " there is enough evidence again.");
        }

        // The clock keeps running during sleep, so even a resume nobody announced is visible.
        var asleep = new PowerLimitDetector();
        Run(asleep, 0, 29, Slow);
        Expect(PowerLimitTransition.None, Run(asleep, 3600, 3629, Slow),
            "A gap in the readings must not be bridged.");
        Expect(PowerLimitTransition.Started, Run(asleep, 3630, 3631, Slow), "Detection should resume afterwards.");

        // Every reading is an average over its own interval: one of 20 seconds outweighs ten of one.
        var uneven = new PowerLimitDetector();
        uneven.Observe(0, PowerSource.External, Fast, false);
        uneven.Observe(20_000, PowerSource.External, new CpuPerformanceReading(20, 90, 100), false);
        PowerLimitTransition change = PowerLimitTransition.None;
        for (long now = 21_000; now <= 30_000; now += 1000)
            change = uneven.Observe(now, PowerSource.External, new CpuPerformanceReading(80, 60, 100), false);
        Expect(PowerLimitTransition.Started, change, "Twenty slow seconds and ten fast ones average 40 % speed.");
        Check.True(Math.Abs(uneven.Performance - 40) < 0.001 && Math.Abs(uneven.Busy - 80) < 0.001,
            "The averages should be weighted by time.");

        // Far more ticks than any poll interval produces: the average must stay correct.
        var crowded = new PowerLimitDetector();
        for (long now = 0; now <= 90_000; now += 50)
            Expect(PowerLimitTransition.None, crowded.Observe(now, PowerSource.External, Fast, false),
                "A fast CPU must stay unreported at any tick rate.");
    }

    public static void MonitorFollowsSettingAndCharger()
    {
        var fake = new FakeCounters { Reading = Slow };
        long now = 0;
        var source = PowerSource.Battery;
        int opened = 0;
        using var monitor = new PowerLimitMonitor(() => now, () => source, () => { opened++; return fake; });
        PowerLimitTransition RunFor(int seconds, bool enabled = true)
        {
            PowerLimitTransition last = PowerLimitTransition.None;
            for (int i = 0; i < seconds; i++)
            {
                now += 1000;
                PowerLimitTransition change = monitor.Poll(enabled, thermalLimit: false);
                if (change != PowerLimitTransition.None) last = change;
            }
            return last;
        }

        RunFor(60);
        Check.Equal(0, opened, "Nothing should be opened or read on battery.");

        source = PowerSource.External;
        Expect(PowerLimitTransition.Started, RunFor(35), "The slowdown should be found on external power.");
        Check.Equal(1, opened, "The counters should be opened once.");
        Check.True(Math.Abs(monitor.FrequencyGhz - 0.616) < 0.001, "28 % of 2.2 GHz should be reported as 0.6 GHz.");

        // Unplugged and plugged back in between two ticks: both ticks see external power.
        monitor.NotifyPowerSourceChanged();
        Expect(PowerLimitTransition.Ended, RunFor(1), "Pulling the charger must end the state even if no tick saw it.");
        Expect(PowerLimitTransition.None, RunFor(29), "Reconnecting must start a new 30-second window.");
        Expect(PowerLimitTransition.Started, RunFor(5), "A slowdown that is still there should be reported again.");

        Expect(PowerLimitTransition.Ended, RunFor(1, enabled: false), "Turning detection off must clear the state.");
        Check.True(fake.Disposed, "Turning detection off should close the counters.");
        int reads = fake.Reads;
        Expect(PowerLimitTransition.None, RunFor(60, enabled: false), "Nothing may be reported while it is off.");
        Check.Equal(reads, fake.Reads, "Nothing should be read while it is off.");

        // A computer without working counters: one attempt, and another only after a rescan.
        int attempts = 0;
        using var broken = new PowerLimitMonitor(() => now, () => PowerSource.External, () => { attempts++; return null; });
        for (int i = 0; i < 60; i++)
        {
            now += 1000;
            Expect(PowerLimitTransition.None, broken.Poll(true, false), "Missing counters mean unknown, not slow.");
        }
        Check.Equal(1, attempts, "A failed open must not be repeated on every tick.");
        broken.Restart();
        broken.Poll(true, false);
        Check.Equal(2, attempts, "A rescan should try again.");
    }

    /// <summary>The real polling tick, without hardware: event, log line and the setting.</summary>
    public static void ServiceReportsAndClears()
    {
        using var log = new DiagnosticBundleTests.ScopedLog();
        long now = 0;
        var config = new AppConfig();
        using var service = new SensorService(() => config,
            new PowerLimitMonitor(() => now, () => PowerSource.External, () => new FakeCounters { Reading = Slow }));
        // Keep the check independent of this computer's temperature and driver.
        SetField(service, "_intelThermalStatusInitializationAttempted", true);
        var events = new List<PowerLimitEvent>();
        service.PowerLimitChanged += events.Add;
        void RunFor(int seconds)
        {
            for (int i = 0; i < seconds; i++) { now += 1000; PollMethod.Invoke(service, null); }
        }

        RunFor(25);
        // A set stop event makes the rescan return right after the part under test, before it
        // would open real hardware.
        var stop = (ManualResetEventSlim)typeof(SensorService)
            .GetField("_stopEvent", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        stop.Set();
        service.RescanHardware(); // a resume from sleep takes this path as well
        RunFor(30);
        Check.Equal(0, events.Count, "Readings from before a rescan must not count.");

        RunFor(120);
        Check.Equal(1, events.Count, "A lasting slowdown should raise one event.");
        Check.True(events[0].Started && events[0].CpuPowerWatts is null && events[0].ChargePowerWatts is null,
            "Power readings that are not available must be left out, not reported as 0 W.");

        config = new AppConfig { PowerLimitDetectionEnabled = false };
        RunFor(120);
        Check.Equal(2, events.Count, "Turning detection off should end the state once and then stay quiet.");
        Check.True(!events[1].Started, "The second event should be the end.");
        Check.Equal(0L, service.GetHealthSnapshot().FailedPollCount, "No tick may fail because of the detection.");

        string text = File.ReadAllText(log.LogPath);
        Check.True(text.Contains("[power] Possible power-supply limit started: 0.6 GHz, perf 28%, busy 75%", StringComparison.Ordinal)
                   && text.Contains("[power] Possible power-supply limit ended:", StringComparison.Ordinal),
            "Both ends should be in winmonitor.log together with the readings.");
    }

    /// <summary>The power readings of an event, as LibreHardwareMonitor presents them.</summary>
    public static void PowerReadingsAreQuoted()
    {
        PowerLimitEvent[] unplugged = EventsWith(cpuWatts: 6.1f, "Charge Rate", batteryWatts: 18f);
        Check.True(unplugged[0].CpuPowerWatts == 6.1f && unplugged[0].ChargePowerWatts == 18f,
            "Both readings should be quoted when a slowdown starts.");
        Check.True(unplugged[1].CpuPowerWatts == 6.1f && unplugged[1].ChargePowerWatts is null,
            "Right after unplugging, the last charging power is out of date.");
        PowerLimitEvent[] recovered = EventsWith(cpuWatts: 6.1f, "Charge Rate", batteryWatts: 18f, unplug: false);
        Check.True(recovered[1].CpuPowerWatts == 6.1f && recovered[1].ChargePowerWatts == 18f,
            "A slowdown that ends with the charger connected should quote both readings again.");

        PowerLimitEvent[] draining = EventsWith(cpuWatts: 0f, "Discharge Rate", batteryWatts: 9.5f);
        Check.True(draining[0].ChargePowerWatts == -9.5f,
            "A battery that drains on external power is evidence and must not look like charging.");
        Check.True(draining[0].CpuPowerWatts is null, "0 W means that the CPU power could not be read.");
        Check.Equal(0f, EventsWith(null, "Charge/Discharge Rate", 0f)[0].ChargePowerWatts ?? -1f,
            "A battery at rest is a valid reading.");
    }

    private static PowerLimitEvent[] EventsWith(float? cpuWatts, string batterySensor, float? batteryWatts,
        bool unplug = true)
    {
        long now = 0;
        var source = PowerSource.External;
        var counters = new FakeCounters { Reading = Slow };
        using var service = new SensorService(() => new AppConfig(),
            new PowerLimitMonitor(() => now, () => source, () => counters));
        object Entry(HardwareType type, string name, float? watts) => Activator.CreateInstance(
            typeof(SensorService).GetNestedType("SensorEntry", BindingFlags.NonPublic)!,
            FakeNode.Create<ISensor>(("Name", name), ("Value", watts)),
            FakeNode.Create<IHardware>(("HardwareType", type)), "/" + name)!;

        SetField(service, "_intelThermalStatusInitializationAttempted", true); // no driver access from a check
        SetField(service, "_cpuPowerSensor", Entry(HardwareType.Cpu, "CPU Package", cpuWatts));
        SetField(service, "_batteryPowerSensor", Entry(HardwareType.Battery, batterySensor, batteryWatts));
        var events = new List<PowerLimitEvent>();
        service.PowerLimitChanged += events.Add;
        for (int i = 0; i < 80; i++)
        {
            if (i == 40 && unplug) source = PowerSource.Battery;
            if (i == 40 && !unplug) counters.Reading = Fast;
            now += 1000;
            PollMethod.Invoke(service, null);
        }
        Check.Equal(2, events.Count, "The slowdown should start and end once.");
        return events.ToArray();
    }

    /// <summary>
    /// The temperature is needed to rule heat out, also when the user switched the throttle sensor
    /// off. That must not cost anything where the detection cannot report, for example on battery.
    /// </summary>
    public static void HeatIsWatchedOnlyOnExternalPower()
    {
        long now = 0;
        var source = PowerSource.Battery;
        var config = new AppConfig { ThrottleIndicatorEnabled = false };
        using var service = new SensorService(() => config,
            new PowerLimitMonitor(() => now, () => source, () => new FakeCounters { Reading = Slow }));
        IHardware cpu = FakeNode.Create<IHardware>(("HardwareType", HardwareType.Cpu));
        ISensor temperature = FakeNode.Create<ISensor>(("Name", "CPU Package"), ("Value", 97f));
        SetField(service, "_intelThermalStatusInitializationAttempted", true); // no driver access from a check
        SetField(service, "_throttleFallbackSensor", Activator.CreateInstance(
            typeof(SensorService).GetNestedType("ThrottleInput", BindingFlags.NonPublic)!, temperature, cpu)!);
        service.SetActiveSensorIds(Array.Empty<string>()); // smart polling with nothing to show
        int events = 0;
        service.PowerLimitChanged += _ => events++;
        int UpdatesDuring(int ticks)
        {
            int before = ((FakeNode)(object)cpu).Updates;
            for (int i = 0; i < ticks; i++) { now += 1000; PollMethod.Invoke(service, null); }
            return ((FakeNode)(object)cpu).Updates - before;
        }

        Check.Equal(0, UpdatesDuring(50), "The CPU must not be polled for this feature on battery.");
        source = PowerSource.External;
        UpdatesDuring(2);
        Check.Equal(50, UpdatesDuring(50), "On external power its temperature has to be current.");
        Check.Equal(0, events, "A CPU at 97 °C is slow because of heat, even if the throttle sensor is off.");
        source = PowerSource.Battery;
        UpdatesDuring(1);
        Check.Equal(0, UpdatesDuring(50), "Unplugging should stop it again.");
        source = PowerSource.External;
        config = new AppConfig { ThrottleIndicatorEnabled = false, PowerLimitDetectionEnabled = false };
        Check.Equal(0, UpdatesDuring(50), "With both settings off the CPU must not be polled either.");
    }

    /// <summary>
    /// The whole way through the polling tick: a hot CPU is no power problem, whether or not the
    /// throttle sensor is shown, and the power event of Windows ends a warning at once.
    /// </summary>
    public static void ServiceRulesOutHeatAndNoticesTheCharger()
    {
        foreach (bool throttleSensor in new[] { true, false })
        {
            long now = 0;
            var config = new AppConfig { ThrottleIndicatorEnabled = throttleSensor, ThrottleSustainSeconds = 0 };
            using var service = new SensorService(() => config,
                new PowerLimitMonitor(() => now, () => PowerSource.External, () => new FakeCounters { Reading = Slow }));
            ISensor temperature = FakeNode.Create<ISensor>(("Name", "CPU Package"), ("Value", 97f));
            SetField(service, "_intelThermalStatusInitializationAttempted", true); // no driver access from a check
            SetField(service, "_throttleFallbackSensor", Activator.CreateInstance(
                typeof(SensorService).GetNestedType("ThrottleInput", BindingFlags.NonPublic)!,
                temperature, FakeNode.Create<IHardware>(("HardwareType", HardwareType.Cpu)))!);
            var events = new List<bool>();
            service.PowerLimitChanged += e => events.Add(e.Started);
            void RunFor(int seconds)
            {
                for (int i = 0; i < seconds; i++) { now += 1000; PollMethod.Invoke(service, null); }
            }

            RunFor(120);
            Check.Equal(0, events.Count, "At 97 °C heat explains the slowdown (throttle sensor on: " + throttleSensor + ").");
            ((FakeNode)(object)temperature).Set("Value", 60f);
            RunFor(40);
            Check.Sequence(new[] { true }, events.ToArray(), "At 60 °C the same slowdown should be reported.");
            service.NotifyPowerSourceChanged();
            RunFor(1);
            Check.Sequence(new[] { true, false }, events.ToArray(), "The charger event should end it on the next tick.");
        }
    }

    public static void PowerSourceMapping()
    {
        PowerSource Map(PowerLineStatus line, BatteryChargeStatus battery) => PowerLimitMonitor.ToPowerSource(line, battery);
        Check.True(Map(PowerLineStatus.Online, BatteryChargeStatus.High) == PowerSource.External
                   && Map(PowerLineStatus.Online, BatteryChargeStatus.Charging | BatteryChargeStatus.Low) == PowerSource.External,
            "A laptop on its charger runs on external power.");
        Check.True(Map(PowerLineStatus.Offline, BatteryChargeStatus.High) == PowerSource.Battery,
            "A laptop without its charger runs on battery.");
        Check.True(Map(PowerLineStatus.Unknown, BatteryChargeStatus.High) == PowerSource.Unknown,
            "An unknown line state must not be guessed.");
        Check.True(Map(PowerLineStatus.Online, BatteryChargeStatus.NoSystemBattery) == PowerSource.Unknown
                   && Map(PowerLineStatus.Online, BatteryChargeStatus.Unknown) == PowerSource.Unknown,
            "Without a battery nobody may be told to unplug the computer.");
    }

    private static readonly MethodInfo PollMethod =
        typeof(SensorService).GetMethod("Poll", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void SetField(SensorService service, string field, object value)
        => typeof(SensorService).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, value);

    /// <summary>Answers property reads of a LibreHardwareMonitor interface with fixed values.</summary>
    internal class FakeNode : DispatchProxy
    {
        private readonly Dictionary<string, object?> _values = new();
        public int Updates { get; private set; }

        public static T Create<T>(params (string Property, object? Value)[] values) where T : class
        {
            T proxy = Create<T, FakeNode>();
            foreach ((string property, object? value) in values)
                ((FakeNode)(object)proxy).Set(property, value);
            return proxy;
        }

        public void Set(string property, object? value) => _values["get_" + property] = value;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IHardware.Update)) return _values[method.Name];
            Updates++;
            return null;
        }
    }

    public static void EventTextAndDefaults()
    {
        Check.True(JsonSerializer.Deserialize<AppConfig>("{\"SchemaVersion\":4}")!.PowerLimitDetectionEnabled,
            "An existing configuration without the setting should have the detection on.");

        string language = Loc.Current;
        CultureInfo culture = CultureInfo.CurrentCulture;
        try
        {
            Loc.Initialize("zh-TW");
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("zh-TW");
            Check.Equal("CPU 過熱降頻", Loc.T("throttle.sensor"),
                "The sensor name must say that it covers heat only, like the English name does.");
            Check.Equal("CPU 只跑到 0.6 GHz。請拔掉充電器約 10 秒再插回；若常發生，請改用原廠充電器直插筆電。",
                Loc.F("power_limit.toast_body", "0.6"), "The notification should match the requested wording.");

            var started = new PowerLimitEvent(true, 28.8, 72.4, 0.634, CpuPowerWatts: 6.12f, ChargePowerWatts: 18f);
            Check.Equal("0.6 GHz（基準頻率的 29%），負載 72%，CPU 功耗 6.1 W，充電功率 18.0 W", started.Describe(),
                "The event should list every reading that was available.");
            Check.Equal("0.6 GHz（基準頻率的 29%），負載 72%",
                (started with { CpuPowerWatts = null, ChargePowerWatts = null }).Describe(),
                "Missing readings should be left out.");
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            Check.Equal("Possible power-supply limit started: 0.6 GHz, perf 29%, busy 72%, CPU 6.1 W, charging 18.0 W",
                started.ToLogText(), "The log must not depend on the display language.");

            ThermalEventLog.Clear();
            ThermalEventLog.Record(ThermalEventKind.PowerLimitStarted, Loc.T("power_limit.event"), 28.8f, "0.6 GHz");
            ThermalEventLog.Record(ThermalEventKind.PowerLimitEnded, Loc.T("power_limit.event"), 28.8f, "0.6 GHz");
            string[] lines = ThermalEventLog.Describe(12).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Check.True(lines.Length == 4 && lines[0].Contains("POWER<  CPU 可能供電不足", StringComparison.Ordinal)
                       && lines[1] == "    0.6 GHz" && lines[2].Contains("POWER>  CPU 可能供電不足", StringComparison.Ordinal)
                       && lines[3] == "    0.6 GHz",
                "The event list should show both ends, each with its readings on a line of its own.");
        }
        finally
        {
            ThermalEventLog.Clear();
            Loc.Initialize(language);
            CultureInfo.CurrentCulture = culture;
        }
    }

    /// <summary>The Windows counters themselves. A build server may not offer usable values.</summary>
    public static void WindowsCountersAreReadable()
    {
        Check.True(CpuPerformanceCounters.TryOpen("No Such Counter Set") is null,
            "A missing counter set must be reported as unavailable, not thrown.");

        using CpuPerformanceCounters? counters = CpuPerformanceCounters.TryOpen();
        if (counters is null) return;
        Check.True(counters.BaseFrequencyGhz is > 0.2 and < 10, "The base frequency should be plausible.");

        Thread.Sleep(200);
        bool readable = counters.TryRead(out CpuPerformanceReading reading);
        Check.True(!readable || (reading.Performance is > 0 and < 1000 && reading.Busy is >= 0 and <= 100
                                 && reading.PerformanceLimit is >= 0 and <= 100),
            "The counters should return plausible percentages: " + reading + ".");

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 20; i++)
        {
            Thread.Sleep(10);
            readable &= counters.TryRead(out _);
        }
        // A failure is logged once, so only a clean run says something about allocations.
        if (readable)
            Check.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before, "Reading the counters must not allocate.");
    }

    private static void Expect(PowerLimitTransition expected, PowerLimitTransition actual, string message)
        => Check.True(expected == actual, message + " Expected " + expected + ", got " + actual + ".");

    private static void AssertSilent(string cause, CpuPerformanceReading? reading,
        PowerSource source = PowerSource.External, bool thermalLimit = false)
    {
        var detector = new PowerLimitDetector();
        for (long now = 0; now <= 120_000; now += 2000)
            Expect(PowerLimitTransition.None, detector.Observe(now, source, reading, thermalLimit),
                "The detection must stay quiet for " + cause + ".");
    }

    /// <summary>One tick per second, both ends included. Returns the last change, if there was one.</summary>
    private static PowerLimitTransition Run(PowerLimitDetector detector, int fromSecond, int toSecond,
        CpuPerformanceReading? reading, bool thermalLimit = false)
    {
        PowerLimitTransition last = PowerLimitTransition.None;
        for (int second = fromSecond; second <= toSecond; second++)
        {
            PowerLimitTransition change = detector.Observe(second * 1000L, PowerSource.External, reading, thermalLimit);
            if (change != PowerLimitTransition.None) last = change;
        }
        return last;
    }

    private static IEnumerable<(long Time, CpuPerformanceReading Reading)> Parse(string recording)
    {
        foreach (string entry in recording.Split(", "))
        {
            string[] parts = entry.Split(' ', '/');
            yield return ((long)TimeSpan.Parse(parts[0], CultureInfo.InvariantCulture).TotalMilliseconds,
                new CpuPerformanceReading(double.Parse(parts[1], CultureInfo.InvariantCulture),
                    double.Parse(parts[2], CultureInfo.InvariantCulture), 100));
        }
    }

    private sealed class FakeCounters : ICpuPerformanceCounters
    {
        public CpuPerformanceReading Reading { get; set; }
        public int Reads { get; private set; }
        public bool Disposed { get; private set; }
        public double BaseFrequencyGhz => 2.2;

        public bool TryRead(out CpuPerformanceReading reading)
        {
            Reads++;
            reading = Reading;
            return true;
        }

        public void Dispose() => Disposed = true;
    }
}
