using System.IO.Compression;
using System.Reflection;
using System.Text.Json.Nodes;
using WinMonitor.Config;
using WinMonitor.Core;

namespace WinMonitor.Tests;

/// <summary>Privacy boundary and file handling of the exported support bundle.</summary>
internal static class DiagnosticBundleTests
{
    // The prefix Diag writes in front of every record.
    private const string Stamp = "2026-01-02 03:04:05.678 ";

    public static void Contents()
    {
        using var scope = new ScopedLog();
        const string privateSensorId = "/storage/private-serial-123/temperature";
        const string privateProfileName = "Confidential customer profile";
        const string privateRename = "Alice private SSD";
        const string privateHardwareName = "PrivateDrive SERIAL-SECRET";
        const string privateEmail = "owner@example.test";
        const string privateGuid = "12345678-1234-4234-9234-1234567890ab";
        const string privateIp = "192.168.10.25";
        const string privateMac = "00:11:22:33:44:55";

        File.WriteAllText(scope.LogPath + ".1", Stamp + "[backend] Earlier degraded-mode transition\r\n");
        scope.Append(
            "[backend] Essentials failed for " + Environment.MachineName,
            "[backend] Current user " + Environment.UserName,
            "[history] Backfill failed for " + privateSensorId,
            "[backend] Device " + privateHardwareName,
            "[backend] Device Private workstation model",
            "[backend] Label " + privateRename,
            "[ec] Label Private fan label",
            "[config] Profile " + privateProfileName,
            @"[history] Access denied at C:\Users\Alice\Private Folder\history.bin",
            "[backend] Contact " + privateEmail,
            "[backend] Correlation " + privateGuid,
            "[backend] Address " + privateIp,
            "[backend] Adapter " + privateMac,
            "[backend] Serial number: SERIAL-SECRET");

        var config = new AppConfig
        {
            Language = "zh-TW",
            UseFahrenheit = true,
            PollIntervalMs = 5000,
            ActiveProfile = privateProfileName,
            Profiles = new List<Profile>
            {
                new()
                {
                    Name = privateProfileName,
                    TrayIcons = new List<TrayIconConfig>
                    {
                        new() { SensorIds = new List<string> { privateSensorId } },
                    },
                },
            },
            Ec = new EcConfig
            {
                Enabled = true,
                Sensors = new List<EcSensorDef>
                {
                    new() { Enabled = true, Name = "Private fan label", Register = 0x40 },
                },
            },
        };
        config.SensorOverrides[privateSensorId] = new SensorOverride
        {
            Rename = privateRename,
            Hidden = true,
            Thresholds = new Thresholds
            {
                Yellow = 60,
                Red = 70,
                AlertEnabled = true,
                PlaySound = true,
                SoundPath = @"C:\Users\Alice\Sounds\private.wav",
            },
        };

        var descriptors = new[]
        {
            Sensor(privateSensorId, privateHardwareName, "Temperature SERIAL-SECRET", privateRename),
            new SensorDescriptor
            {
                Id = "/cpu/load/0",
                HardwareName = "Private workstation model",
                Name = "CPU Total",
                DisplayName = "CPU Total",
                Category = SensorCategory.Cpu,
                Quantity = SensorQuantity.Load,
            },
        };

        var health = new SensorHealthSnapshot(
            IsRunning: true,
            SuccessfulPollCount: 42,
            FailedPollCount: 2,
            NodeUpdateFailureCount: 3,
            LastSuccessfulPollUtc: new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            LastFailureUtc: new DateTime(2026, 1, 2, 3, 4, 0, DateTimeKind.Utc),
            LastPollDurationMs: 15,
            LastSnapshotCount: 2,
            DescriptorCount: 2,
            LastFailure: @"IOException: failed at C:\Users\Alice\Private\sensor.dat");

        DiagnosticBundleSnapshot snapshot = DiagnosticBundleExporter.Capture(
            config,
            descriptors,
            id => id == privateSensorId ? 51f : null,
            health,
            isElevated: false,
            cpuTelemetryAvailable: false,
            pawnIoDetected: true,
            pawnIoVersion: new Version(2, 2, 0),
            sessionHistoryBytes: 4096,
            sessionHistoryTruncated: true,
            sessionHistoryFaulted: true,
            diagnosticLogPath: scope.LogPath);

        string bundlePath = Path.Combine(scope.Directory, "support.zip");
        Check.Equal(Path.GetFullPath(bundlePath), DiagnosticBundleExporter.Export(bundlePath, snapshot),
            "The exporter should return the completed bundle path.");

        using var archive = ZipFile.OpenRead(bundlePath);
        string[] entryNames = archive.Entries.Select(entry => entry.FullName).Order().ToArray();
        Check.Sequence(new[] { "README.txt", "recent-diagnostics.log", "summary.json" }, entryNames,
            "A support bundle should contain only the documented de-identified files.");

        string summary = ReadEntry(archive, "summary.json");
        string recent = ReadEntry(archive, "recent-diagnostics.log");
        string allText = string.Join("\n", archive.Entries.Select(entry => ReadEntry(archive, entry.FullName)));
        JsonNode summaryNode = JsonNode.Parse(summary)
            ?? throw new InvalidOperationException("The diagnostic summary should be valid JSON.");

        Check.Equal(1, summaryNode["bundleFormatVersion"]!.GetValue<int>(),
            "The summary should version the bundle format.");
        Check.Equal(typeof(DiagnosticBundleExporter).Assembly.GetName().Version!.ToString(3),
            summaryNode["application"]!["version"]!.GetValue<string>(),
            "The summary should include the WinMonitor application version.");
        JsonArray capabilities = summaryNode["sensorCapabilities"]!["capabilities"]!.AsArray();
        JsonNode storage = capabilities.Single(entry => entry!["category"]!.GetValue<string>() == "Storage")!;
        JsonNode cpu = capabilities.Single(entry => entry!["category"]!.GetValue<string>() == "Cpu")!;
        Check.Equal(1, storage["reportingCount"]!.GetValue<int>(), "A sensor with a reading should count as reporting.");
        Check.Equal(0, cpu["reportingCount"]!.GetValue<int>(), "A sensor without a reading must not count as reporting.");
        Check.True(summaryNode["diagnostics"]!["sessionHistoryFaulted"]!.GetValue<bool>(),
            "Support should see that part of the history could not be written.");
        Check.Equal("IOException: failed at <path>",
            summaryNode["diagnostics"]!["failureReason"]!.GetValue<string>(),
            "Failure reasons should remain useful after path redaction.");
        Check.True(recent.Contains("Earlier degraded-mode transition", StringComparison.Ordinal),
            "The rolled diagnostic generation should be included before the active log.");
        foreach (string token in new[] { "<path>", "<email>", "<guid>", "<ip-address>", "<mac-address>" })
            Check.True(recent.Contains(token, StringComparison.Ordinal),
                "Recent diagnostics should show where an identifier was removed: " + token);

        AssertAbsent(allText, privateSensorId, privateProfileName, privateRename, privateHardwareName,
            privateEmail, privateGuid, privateIp, privateMac, "SERIAL-SECRET", "Alice", "Private Folder",
            "Private fan label", "Private workstation model");
        AssertAbsent(recent, Environment.MachineName, Environment.UserName);
    }

    /// <summary>
    /// The log also records which application was in the foreground when the machine got hot. That
    /// helps its owner and must not travel with a de-identified bundle.
    /// </summary>
    public static void ThermalEventsAreWithheld()
    {
        using var scope = new ScopedLog();
        // The real writer, so a change to its category or wording cannot slip past the exporter.
        ThermalEventLog.Record(ThermalEventKind.ThrottleStarted, "Removed sensor label", 1f);
        ThermalEventLog.Record(ThermalEventKind.PowerLimitStarted, "Removed sensor label", 97.5f, "0.6 GHz");
        string foreground = ThermalEventLog.Recent(1)[0].ForegroundProcess;
        ThermalEventLog.Clear();
        string powerLimit = new PowerLimitEvent(true, 28, 75, 0.6, CpuPowerWatts: 6.1f, ChargePowerWatts: 18f).ToLogText();
        Diag.Log("power", powerLimit);
        scope.Append("[thermal] Alert Removed sensor label 97.5 while SecretApp");

        // No descriptors: the sensor was renamed or unplugged after the line was written, so no
        // current label could be used to find it.
        string recent = ExportLog(scope);
        Check.True(recent.Contains("[thermal] ThrottleStarted", StringComparison.Ordinal)
                   && recent.Contains(Stamp + "[thermal] Alert", StringComparison.Ordinal),
            "Support still needs to see that a thermal event happened, of which kind, and when.");
        Check.True(recent.Contains("[thermal] PowerLimitStarted <withheld>", StringComparison.Ordinal)
                   && recent.Contains("[power] " + powerLimit, StringComparison.Ordinal),
            "The readings of a suspected power-supply limit are shared, the application in front is not.");
        AssertAbsent(recent, "Removed sensor label", "97.5", "SecretApp");
        if (foreground.Length > 0) AssertAbsent(recent, " while " + foreground);
    }

    /// <summary>A log category nobody reviewed for sharing must not be shared by default.</summary>
    public static void UnreviewedLogTextIsWithheld()
    {
        using var scope = new ScopedLog();
        scope.Append("[future] Opened project Falcon", "[sensors] Hardware rescan starting (descriptors=41)");
        File.AppendAllText(scope.LogPath, "a line torn off by a crash: project Falcon\r\n");
        // The next record can also end up on the same line as the torn one, in front of it a
        // category that is shared.
        scope.Append("[history] Session spool wri" + Stamp + "[thermal] Alert Falcon disk 97.5 while SecretApp");

        string recent = ExportLog(scope);
        Check.True(recent.Contains(Stamp + "[future]", StringComparison.Ordinal),
            "An unreviewed entry should still show when it happened and where it came from.");
        Check.True(recent.Contains("Hardware rescan starting (descriptors=41)", StringComparison.Ordinal),
            "Reviewed lifecycle entries should stay readable.");
        AssertAbsent(recent, "Falcon", "SecretApp", "97.5");
    }

    /// <summary>
    /// Identifiers overlap: a label can contain the hardware name, the machine name or an address.
    /// Removing the shorter one first must not leave the rest of the longer one readable.
    /// </summary>
    public static void OverlappingIdentifiersLeaveNoRemainder()
    {
        using var scope = new ScopedLog();
        string machineLabel = Environment.MachineName + "-payroll";
        var descriptors = new[]
        {
            Sensor("/disk/0", "Samsung SSD", "Samsung SSD 990 SN77812", machineLabel),
            Sensor("/disk/1", "Spare", "owner@example.test spare disk", "Spare"),
        };
        scope.Append("[backend] Lost " + machineLabel, "[backend] Lost owner@example.test spare disk");
        SensorHealthSnapshot health = default(SensorHealthSnapshot) with
        {
            LastFailure = "IOException: Samsung SSD 990 SN77812 did not respond",
        };

        string bundlePath = Path.Combine(scope.Directory, "support.zip");
        DiagnosticBundleExporter.Export(bundlePath, Capture(scope, descriptors, health));
        using var archive = ZipFile.OpenRead(bundlePath);
        string reason = JsonNode.Parse(ReadEntry(archive, "summary.json"))!["diagnostics"]!["failureReason"]!.GetValue<string>();
        Check.Equal("IOException: <redacted> did not respond", reason,
            "The failure reason should lose the whole label and nothing else.");
        AssertAbsent(ReadEntry(archive, "recent-diagnostics.log"), "payroll", "spare disk", "example.test");
    }

    /// <summary>
    /// The log outlives the configuration. Lines from older versions and config parse errors carry
    /// sensor ids, and a battery id contains its model, for hardware that is no longer listed.
    /// </summary>
    public static void HistoricalIdentifiersAreRedacted()
    {
        using var scope = new ScopedLog();
        const string id = "/battery/LGC-LGC8.7_1/level/0";
        scope.Append(
            "[history] Chart history backfill failed for " + id + " -- IOException: disk error",
            "[config] Config corrupt; backed up to config.json.bak and reset to defaults -- JsonException: "
                + "The JSON value could not be converted to System.Single. Path: $.SensorOverrides['" + id
                + "'].Thresholds.Yellow | LineNumber: 5 | BytePositionInLine: 20.",
            "[backend] Device SerialNumber=S6B0 NL0T 123456, ServiceTag: ABC1234",
            "[backend] Could not load LibreHardwareMonitorLib, Version=0.9.6.0, Culture=neutral");

        string recent = ExportLog(scope);
        AssertAbsent(recent, "LGC", "S6B0", "NL0T", "123456", "ABC1234");
        Check.True(recent.Contains("IOException: disk error", StringComparison.Ordinal)
                   && recent.Contains("$.SensorOverrides['<sensor-id>'].Thresholds.Yellow | LineNumber: 5", StringComparison.Ordinal),
            "The error itself and the location of a bad setting are what support needs.");
        Check.True(recent.Contains("reset to defaults", StringComparison.Ordinal),
            "The stock profile name \"Default\" is not an identifier and must not blank ordinary words.");
        Check.True(recent.Contains("Version=0.9.6.0", StringComparison.Ordinal),
            "A four-part assembly version is not an IP address.");
    }

    /// <summary>Two or three characters is a complete Chinese name, and Chinese has no word breaks.</summary>
    public static void ShortUserLabelsAreRedacted()
    {
        using var scope = new ScopedLog();
        var config = new AppConfig();
        config.SensorOverrides["/disk/0"] = new SensorOverride { Rename = "小明" };
        config.SensorOverrides["/disk/1"] = new SensorOverride { Rename = "Al" };
        scope.Append("[backend] 無法讀取小明的裝置", "[backend] Lost Al, Allocation failed");

        string bundlePath = Path.Combine(scope.Directory, "support.zip");
        DiagnosticBundleExporter.Export(bundlePath, Capture(scope, config: config));
        using var archive = ZipFile.OpenRead(bundlePath);
        string recent = ReadEntry(archive, "recent-diagnostics.log");
        Check.True(recent.Contains("無法讀取<redacted>的裝置", StringComparison.Ordinal),
            "A short Chinese label must be found inside running text.");
        Check.True(recent.Contains("Lost <redacted>, Allocation failed", StringComparison.Ordinal),
            "A short Latin label must be removed as a word without damaging other words.");
    }

    /// <summary>
    /// Chinese text has no spaces around names and addresses, and regular expressions count Chinese
    /// characters as letters. Neither may keep an identifier readable.
    /// </summary>
    public static void IdentifiersInChineseTextAreRedacted()
    {
        using var scope = new ScopedLog();
        var config = new AppConfig();
        config.SensorOverrides["/disk/0"] = new SensorOverride { Rename = "Bob" };
        scope.Append(
            "[backend] 使用者Bob沒有權限",
            "[backend] 聯絡owner@example.test處理",
            "[backend] 識別碼12345678-1234-4234-9234-1234567890ab無效",
            "[backend] 網卡00:11:22:33:44:55離線",
            "[backend] 位址192.168.10.25逾時",
            "[backend] 裝置serial number：S6B0 NL0T，已中斷連線",
            "[backend] 讀取/battery/LGC-LGC8.7_1/level/0失敗",
            "[backend] 溫度/風扇/電壓都無法讀取");

        string bundlePath = Path.Combine(scope.Directory, "support.zip");
        DiagnosticBundleExporter.Export(bundlePath, Capture(scope, config: config));
        using var archive = ZipFile.OpenRead(bundlePath);
        string recent = ReadEntry(archive, "recent-diagnostics.log");
        AssertAbsent(recent, "Bob", "owner", "example.test", "1234567890ab", "00:11:22", "192.168", "S6B0", "NL0T", "LGC");
        foreach (string readable in new[]
                 {
                     "使用者<redacted>沒有權限", "聯絡<email>處理", "識別碼<guid>無效", "網卡<mac-address>離線",
                     "位址<ip-address>逾時", "serial number：<redacted>，已中斷連線", "讀取<sensor-id>", "溫度/風扇/電壓都無法讀取",
                 })
            Check.True(recent.Contains(readable, StringComparison.Ordinal),
                "Only the identifier should be removed from the text: " + readable);
    }

    /// <summary>LibreHardwareMonitor has sensors that are simply called "Memory" or "Voltage".</summary>
    public static void ErrorTextStaysReadable()
    {
        using var scope = new ScopedLog();
        const string error = "OutOfMemoryException: Insufficient memory to continue the execution of the program.";
        scope.Append("[backend] Reading failed -- " + error);
        SensorHealthSnapshot health = default(SensorHealthSnapshot) with { LastFailure = error };

        string bundlePath = Path.Combine(scope.Directory, "support.zip");
        DiagnosticBundleExporter.Export(bundlePath, Capture(scope, new[] { Sensor("/ram/0", "RAM", "Memory", "Memory") }, health));
        using var archive = ZipFile.OpenRead(bundlePath);
        Check.True(ReadEntry(archive, "recent-diagnostics.log").Contains(error, StringComparison.Ordinal)
                   && ReadEntry(archive, "summary.json").Contains(error, StringComparison.Ordinal),
            "A plain word is not an identifier, and removing it would hide what went wrong.");
    }

    /// <summary>Shortening a full log must not cut an identifier in half and ship the other half.</summary>
    public static void OversizedLogIsCutAfterRedaction()
    {
        using var scope = new ScopedLog();
        string path = @"C:\" + string.Concat(Enumerable.Repeat(@"Alice\", 40)) + "history.bin";
        string line = Stamp + "[history] Access denied at " + path + "\r\n";
        // Two full generations, which is the largest log Diag can leave behind.
        string generation = string.Concat(Enumerable.Repeat(line, 270 * 1024 / line.Length));
        File.WriteAllText(scope.LogPath + ".1", generation);
        File.WriteAllText(scope.LogPath, generation + Stamp + "[app] Shutting down\r\n");

        string recent = ExportLog(scope);
        AssertAbsent(recent, "Alice", "history.bin");
        Check.True(recent.TrimEnd().EndsWith("[app] Shutting down", StringComparison.Ordinal),
            "The newest entries are the ones that must survive.");
        Check.True(recent.Length <= 512 * 1024 + 100, "The exported log should stay bounded.");
    }

    public static void FailedExportPreservesDestination()
    {
        using var scope = new ScopedLog();
        string destination = Path.Combine(scope.Directory, "support.zip");
        File.WriteAllText(destination, "previous bundle");
        DiagnosticBundleSnapshot snapshot = Capture(scope);

        bool threw = false;
        using (new FileStream(destination, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            try { DiagnosticBundleExporter.Export(destination, snapshot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { threw = true; }
        }
        Check.True(threw, "An export that cannot replace its destination must report the failure.");
        Check.Equal("previous bundle", File.ReadAllText(destination), "A failed export must keep the previous file.");
        Check.Equal(0, Directory.GetFiles(scope.Directory, "*.tmp").Length, "A failed export must not leave its temporary file.");

        DiagnosticBundleExporter.Export(destination, snapshot);
        using var archive = ZipFile.OpenRead(destination);
        Check.Equal(3, archive.Entries.Count, "A later export should replace the previous file completely.");
        Check.Equal(0, Directory.GetFiles(scope.Directory, "*.tmp").Length, "A finished export must not leave its temporary file.");
    }

    private static string ExportLog(ScopedLog scope)
    {
        string bundlePath = Path.Combine(scope.Directory, "log-only.zip");
        DiagnosticBundleExporter.Export(bundlePath, Capture(scope));
        using var archive = ZipFile.OpenRead(bundlePath);
        return ReadEntry(archive, "recent-diagnostics.log");
    }

    private static DiagnosticBundleSnapshot Capture(ScopedLog scope, SensorDescriptor[]? descriptors = null,
        SensorHealthSnapshot health = default, AppConfig? config = null)
        => DiagnosticBundleExporter.Capture(config ?? new AppConfig(), descriptors ?? Array.Empty<SensorDescriptor>(),
            _ => null, health, isElevated: false, cpuTelemetryAvailable: false, pawnIoDetected: false,
            pawnIoVersion: null, sessionHistoryBytes: 0, sessionHistoryTruncated: false, sessionHistoryFaulted: false,
            diagnosticLogPath: scope.LogPath);

    private static SensorDescriptor Sensor(string id, string hardware, string name, string displayName) => new()
    {
        Id = id,
        HardwareName = hardware,
        Name = name,
        DisplayName = displayName,
        Category = SensorCategory.Storage,
        Quantity = SensorQuantity.Temperature,
    };

    private static void AssertAbsent(string text, params string[] values)
    {
        foreach (string value in values)
            Check.True(!text.Contains(value, StringComparison.OrdinalIgnoreCase),
                "The support bundle must not contain: " + value);
    }

    private static string ReadEntry(ZipArchive archive, string name)
    {
        ZipArchiveEntry? entry = archive.GetEntry(name);
        Check.True(entry is not null, "The ZIP entry should exist: " + name);
        using var reader = new StreamReader(entry!.Open());
        return reader.ReadToEnd();
    }

    /// <summary>Points Diag at a scratch directory and switches it back off afterwards.</summary>
    internal sealed class ScopedLog : IDisposable
    {
        public string Directory { get; } = Path.Combine(Path.GetTempPath(),
            "WinMonitor-bundle-test-" + Guid.NewGuid().ToString("N"));

        public string LogPath => Path.Combine(Directory, "winmonitor.log");

        public ScopedLog() => Diag.Initialize(Directory);

        public void Append(params string[] entries)
            => File.AppendAllLines(LogPath, entries.Select(entry => Stamp + entry));

        public void Dispose()
        {
            foreach (string field in new[] { "_path", "_rolledPath" })
                typeof(Diag).GetField(field, BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, null);
            System.IO.Directory.Delete(Directory, recursive: true);
        }
    }
}
