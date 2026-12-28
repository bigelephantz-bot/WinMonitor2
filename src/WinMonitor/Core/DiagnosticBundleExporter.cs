using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using WinMonitor.Config;

namespace WinMonitor.Core;

/// <summary>
/// Immutable, already-aggregated input for a support bundle. Capture runs before the file work is
/// queued so the exporter never enumerates mutable UI configuration on a worker thread.
/// </summary>
public sealed class DiagnosticBundleSnapshot
{
    internal DiagnosticBundleSnapshot(
        object document,
        DateTime createdUtc,
        string? diagnosticLogPath,
        string[] sensitiveValues)
    {
        Document = document;
        CreatedUtc = createdUtc;
        DiagnosticLogPath = diagnosticLogPath;
        SensitiveValues = sensitiveValues;
    }

    internal object Document { get; }
    internal DateTime CreatedUtc { get; }
    internal string? DiagnosticLogPath { get; }
    internal string[] SensitiveValues { get; }
}

/// <summary>
/// Creates a small support ZIP whose default contents are aggregated and de-identified. Raw
/// configuration, sensor identifiers/names, hardware names, crash dumps and CSV history are
/// intentionally excluded.
/// </summary>
public static class DiagnosticBundleExporter
{
    private const int BundleFormatVersion = 1;
    private const int MaxRecentDiagnosticChars = 512 * 1024;
    private const int MinHardwareLabelLength = 4;
    private const int MinUserLabelLength = 2;
    private const string StockProfileName = "Default";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        // Localized exception text must stay legible to whoever reviews the file before sharing it.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // The rolling log is written for the person who owns the machine and keeps growing new kinds of
    // entries, so nothing in it is shared by default. These categories were reviewed: they carry
    // lifecycle facts, exception text, battery health and the readings of a suspected power-supply
    // limit. Any other line keeps its time and category and loses the rest. "thermal" is absent on
    // purpose, because it names the application in the foreground.
    private static readonly HashSet<string> ShareableLogCategories = new(StringComparer.Ordinal)
    {
        "app", "backend", "battery", "config", "ec", "export", "history", "logging",
        "native", "power", "sensors", "startup", "tray", "ui",
    };

    private static readonly Regex LogLinePattern = new(
        @"^(?<stamp>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3}) \[(?<category>\w+)\] (?<message>.*)$",
        RegexOptions.CultureInvariant);

    // A record that was torn off mid-write can have the next one glued to it, with its own category.
    private static readonly Regex EmbeddedRecordPattern = new(
        @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} \[\w+\] ", RegexOptions.CultureInvariant);

    // A path can occur inside an OS exception. Once a drive/UNC/file URI starts, redact the
    // remainder of that log line. Losing a little error prose is preferable to leaking a path.
    // Boundaries are spelled out in ASCII: \b and \w count Chinese characters as part of a word, so
    // an address in running Chinese text would have no boundary and stay readable.
    private static readonly (Regex Pattern, string Token)[] RedactionRules =
    {
        (Rule(@"file://.*"), "<path>"),
        (Rule(@"(?<![a-z0-9])(?:[a-z]:[\\/]|\\\\).*"), "<path>"),
        (Rule(@"(?<![a-z0-9._%+-])[a-z0-9._%+-]+@[a-z0-9.-]+\.[a-z]{2,}"), "<email>"),
        (Rule(@"(?<![a-z0-9_])[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}(?![a-z0-9_])"), "<guid>"),
        (Rule(@"(?<![\d.]|version\W{1,2}|\bv)(?:\d{1,3}\.){3}\d{1,3}(?!\d)"), "<ip-address>"), // not Version=0.9.6.0
        (Rule(@"(?<![a-z0-9_])(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}(?![a-z0-9_])"), "<mac-address>"),
        (Rule(@"(?<=(?<![a-z0-9_])(?:serial\s*(?:number|no\.?)?|service\s*tag|(?:computer|machine|host)\s*name|host)\s*[:=：]\s*)[^\s,;，；][^,;，；]*"),
            "<redacted>"),
        // Sensor ids by shape, because the log also covers hardware that is no longer listed: older
        // versions named the sensor in backfill errors, and a config parse error quotes its key.
        (Rule(@"(?<![a-z0-9_/:])/[a-z0-9_][^\s/'""\]]*(?:/[^\s/'""\]]+)+"), "<sensor-id>"),
    };

    private static Regex Rule(string pattern)
        => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Captures only settings and capability aggregates that are useful to support. The latest
    /// value provider is consulted once per descriptor and no sensor id is serialized. Identifying
    /// labels are retained only as an in-memory denylist used to redact the rolling log.
    /// </summary>
    public static DiagnosticBundleSnapshot Capture(
        AppConfig config,
        IReadOnlyList<SensorDescriptor> descriptors,
        Func<string, float?> latestValueProvider,
        SensorHealthSnapshot health,
        bool isElevated,
        bool cpuTelemetryAvailable,
        bool pawnIoDetected,
        Version? pawnIoVersion,
        long sessionHistoryBytes,
        bool sessionHistoryTruncated,
        bool sessionHistoryFaulted,
        string? diagnosticLogPath)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(descriptors);
        ArgumentNullException.ThrowIfNull(latestValueProvider);

        var sensitiveValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var capabilityCounts = new Dictionary<(SensorCategory Category, SensorQuantity Quantity), (int Detected, int Reporting)>();
        for (int i = 0; i < descriptors.Count; i++)
        {
            SensorDescriptor descriptor = descriptors[i];
            AddSensitiveValue(sensitiveValues, descriptor.Id);
            AddSensitiveValue(sensitiveValues, descriptor.HardwareName);
            // A name of one plain word ("Memory", "Voltage") is library vocabulary. It identifies
            // nothing, and removing it would damage error text such as "OutOfMemoryException".
            // Labels the user typed are added below, whatever they look like.
            if (!descriptor.Name.All(char.IsAsciiLetter)) AddSensitiveValue(sensitiveValues, descriptor.Name);
            if (!descriptor.DisplayName.All(char.IsAsciiLetter)) AddSensitiveValue(sensitiveValues, descriptor.DisplayName);
            var key = (descriptor.Category, descriptor.Quantity);
            capabilityCounts.TryGetValue(key, out var counts);

            float? latest = latestValueProvider(descriptor.Id);
            bool reporting = latest is { } value && !float.IsNaN(value);
            capabilityCounts[key] = (counts.Detected + 1, counts.Reporting + (reporting ? 1 : 0));
        }

        CapabilityEntry[] capabilities = capabilityCounts
            .OrderBy(pair => pair.Key.Category)
            .ThenBy(pair => pair.Key.Quantity)
            .Select(pair => new CapabilityEntry(
                pair.Key.Category.ToString(),
                pair.Key.Quantity.ToString(),
                pair.Value.Detected,
                pair.Value.Reporting))
            .ToArray();

        int hiddenSensorCount = 0;
        int renamedSensorCount = 0;
        int customThresholdCount = 0;
        int alertEnabledOverrideCount = 0;
        for (int i = 0; i < config.ChartSensorIds.Count; i++)
            AddSensitiveValue(sensitiveValues, config.ChartSensorIds[i]);
        foreach ((string sensorId, SensorOverride sensorOverride) in config.SensorOverrides)
        {
            AddSensitiveValue(sensitiveValues, sensorId);
            AddSensitiveValue(sensitiveValues, sensorOverride.Rename, MinUserLabelLength);
            if (sensorOverride.Hidden) hiddenSensorCount++;
            if (!string.IsNullOrWhiteSpace(sensorOverride.Rename)) renamedSensorCount++;
            if (sensorOverride.Thresholds is not null)
            {
                customThresholdCount++;
                if (sensorOverride.Thresholds.AlertEnabled) alertEnabledOverrideCount++;
                AddSensitiveValue(sensitiveValues, sensorOverride.Thresholds.SoundPath);
            }
        }
        foreach (Profile profile in config.Profiles)
        {
            // The stock name identifies nobody, and removing it would blank "reset to defaults".
            if (profile.Name != StockProfileName)
                AddSensitiveValue(sensitiveValues, profile.Name, MinUserLabelLength);
            for (int i = 0; i < profile.TrayIcons.Count; i++)
            {
                List<string> sensorIds = profile.TrayIcons[i].SensorIds;
                for (int j = 0; j < sensorIds.Count; j++)
                    AddSensitiveValue(sensitiveValues, sensorIds[j]);
            }
            foreach ((string sensorId, Thresholds? thresholds) in profile.ThresholdOverrides)
            {
                AddSensitiveValue(sensitiveValues, sensorId);
                if (thresholds is null) continue;
                customThresholdCount++;
                if (thresholds.AlertEnabled) alertEnabledOverrideCount++;
                AddSensitiveValue(sensitiveValues, thresholds.SoundPath);
            }
        }

        int enabledEcSensorCount = 0;
        for (int i = 0; i < config.Ec.Sensors.Count; i++)
        {
            AddSensitiveValue(sensitiveValues, config.Ec.Sensors[i].Name, MinUserLabelLength);
            if (config.Ec.Sensors[i].Enabled) enabledEcSensorCount++;
        }

        AddSensitiveValue(sensitiveValues, Environment.MachineName, minLength: 1);
        AddSensitiveValue(sensitiveValues, Environment.UserName, minLength: 1);
        AddSensitiveValue(sensitiveValues, Environment.GetEnvironmentVariable("USERDOMAIN"), minLength: 1);
        string[] identifiers = sensitiveValues.ToArray();

        int activeTrayIconCount = config.Profiles.Count == 0 ? 0 : config.Active.TrayIcons.Count;
        string appVersion = typeof(DiagnosticBundleExporter).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        DateTime createdUtc = DateTime.UtcNow;

        var document = new BundleDocument(
            BundleFormatVersion,
            createdUtc,
            new PrivacySummary(
                DefaultRedactionApplied: true,
                Excluded: new[]
                {
                    "raw configuration and crash logs",
                    "sensor identifiers, sensor names and hardware names",
                    "profile names, user labels, window positions and sound paths",
                    "CSV history and live sensor values, except battery health, capacity and cycle count, "
                        + "and the readings logged with a suspected power-supply limit",
                    "the sensor and foreground application behind each thermal event",
                },
                Redacted: new[]
                {
                    "Windows and file URI paths",
                    "current user, domain and machine names",
                    "email, IPv4 and MAC addresses",
                    "GUIDs and labeled serial or service-tag values",
                    "sensor identifiers and known sensor, hardware, profile and user-label values",
                }),
            new ApplicationSummary(
                Version: appVersion,
                ConfigSchemaVersion: config.SchemaVersion,
                PortableMode: ConfigStore.IsPortable),
            new RuntimeSummary(
                Framework: RuntimeInformation.FrameworkDescription,
                RuntimeVersion: Environment.Version.ToString(),
                OsVersion: RuntimeInformation.OSDescription,
                OsArchitecture: RuntimeInformation.OSArchitecture.ToString(),
                ProcessArchitecture: RuntimeInformation.ProcessArchitecture.ToString()),
            new SettingsSummary(
                Language: config.Language,
                TemperatureUnit: config.UseFahrenheit ? "Fahrenheit" : "Celsius",
                PollIntervalMs: config.PollIntervalMs,
                BatteryAdaptivePolling: config.BatteryAdaptivePolling,
                BatteryPollMultiplier: config.BatteryPollMultiplier,
                EcReadEveryNTicks: config.EcReadEveryNTicks,
                ShowPerCoreTemperatures: config.ShowPerCoreTemps,
                FlagStaticThermalZones: config.FlagStaticZones,
                StartWithWindows: config.StartWithWindows,
                StartupDelaySeconds: config.StartupDelaySeconds,
                StartMinimized: config.StartMinimized,
                BackgroundLoggingEnabled: config.Logging.Enabled,
                BackgroundLoggingIntervalSeconds: config.Logging.IntervalSeconds,
                BackgroundLoggingRetentionDays: config.Logging.RetentionDays,
                CpuThrottleIndicatorEnabled: config.ThrottleIndicatorEnabled,
                CpuThrottleSustainSeconds: config.ThrottleSustainSeconds,
                PowerLimitDetectionEnabled: config.PowerLimitDetectionEnabled,
                EcMonitoringEnabled: config.Ec.Enabled,
                EnabledEcSensorCount: enabledEcSensorCount,
                ProfileCount: config.Profiles.Count,
                ActiveTrayIconCount: activeTrayIconCount,
                SensorOverrideCount: config.SensorOverrides.Count,
                HiddenSensorCount: hiddenSensorCount,
                RenamedSensorCount: renamedSensorCount,
                CustomThresholdCount: customThresholdCount,
                AlertEnabledOverrideCount: alertEnabledOverrideCount),
            new SensorCapabilitySummary(
                DescriptorCount: descriptors.Count,
                IsElevated: isElevated,
                CpuTelemetryAvailable: cpuTelemetryAvailable,
                PawnIoDetected: pawnIoDetected,
                PawnIoVersion: pawnIoVersion?.ToString(),
                Capabilities: capabilities),
            new DiagnosticSummary(
                ServiceRunning: health.IsRunning,
                SuccessfulPollCount: health.SuccessfulPollCount,
                FailedPollCount: health.FailedPollCount,
                NodeUpdateFailureCount: health.NodeUpdateFailureCount,
                LastSuccessfulPollUtc: health.LastSuccessfulPollUtc,
                LastFailureUtc: health.LastFailureUtc,
                LastPollDurationMs: health.LastPollDurationMs,
                LastSnapshotCount: health.LastSnapshotCount,
                FailureReason: string.IsNullOrWhiteSpace(health.LastFailure)
                    ? null
                    : Redact(health.LastFailure, identifiers),
                SessionHistoryBytes: Math.Max(0, sessionHistoryBytes),
                SessionHistoryTruncated: sessionHistoryTruncated,
                SessionHistoryFaulted: sessionHistoryFaulted));

        return new DiagnosticBundleSnapshot(
            document,
            createdUtc,
            diagnosticLogPath,
            identifiers);
    }

    /// <summary>Writes the captured snapshot to an atomic ZIP replacement and returns its path.</summary>
    public static string Export(string path, DiagnosticBundleSnapshot snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(snapshot);

        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrEmpty(directory))
            throw new ArgumentException("The diagnostic bundle path has no parent directory.", nameof(path));
        Directory.CreateDirectory(directory);

        string tempPath = Path.Combine(directory,
            "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp");
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteEntry(archive, "README.txt", BuildReadme(), snapshot.CreatedUtc);
                WriteEntry(archive, "summary.json",
                    JsonSerializer.Serialize(snapshot.Document, JsonOptions) + Environment.NewLine,
                    snapshot.CreatedUtc);
                WriteEntry(archive, "recent-diagnostics.log",
                    ReadRecentDiagnostics(snapshot.DiagnosticLogPath, snapshot.SensitiveValues), snapshot.CreatedUtc);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            return fullPath;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { /* a failed export must preserve its original exception */ }
        }
    }

    /// <summary>
    /// Removes identifiers that can enter diagnostic text through exception messages. Every rule
    /// looks at the original text and overlapping hits are merged. Applying the rules one after
    /// another would let an early replacement split a longer identifier and leave its rest readable.
    /// </summary>
    private static string Redact(string text, IReadOnlyList<string> identifiers)
    {
        var hits = new List<(int Start, int End, string Token)>();
        foreach ((Regex pattern, string token) in RedactionRules)
            foreach (Match match in pattern.Matches(text))
                hits.Add((match.Index, match.Index + match.Length, token));
        foreach (string identifier in identifiers)
        {
            // "Al" also occurs inside ordinary words, so a short Latin name counts only as a whole
            // word. A two-character Chinese name does not: Chinese text has no word breaks.
            bool wholeWord = identifier.Length < MinHardwareLabelLength && identifier.All(char.IsAscii);
            for (int at = 0;
                 (at = text.IndexOf(identifier, at, StringComparison.OrdinalIgnoreCase)) >= 0;
                 at += identifier.Length)
            {
                int end = at + identifier.Length;
                if (wholeWord && ((at > 0 && char.IsAsciiLetterOrDigit(text[at - 1]))
                                  || (end < text.Length && char.IsAsciiLetterOrDigit(text[end])))) continue;
                hits.Add((at, end, "<redacted>"));
            }
        }
        if (hits.Count == 0) return text;

        hits.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        var result = new StringBuilder(text.Length);
        int position = 0;
        for (int i = 0; i < hits.Count;)
        {
            (int start, int end, string token) = hits[i];
            while (++i < hits.Count && hits[i].Start < end) end = Math.Max(end, hits[i].End);
            result.Append(text, position, start - position).Append(token);
            position = end;
        }
        return result.Append(text, position, text.Length - position).ToString();
    }

    private static void AddSensitiveValue(HashSet<string> values, string? value,
        int minLength = MinHardwareLabelLength)
    {
        // Very short hardware and sensor names are generic (CPU, Fan) and would erase useful
        // diagnostics. Anything the user typed counts from two characters on.
        if (!string.IsNullOrWhiteSpace(value) && value.Length >= minLength)
            values.Add(value);
    }

    private static void WriteEntry(ZipArchive archive, string name, string content, DateTime createdUtc)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc));
        using Stream stream = entry.Open();
        using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: false);
        writer.Write(content);
    }

    private static string ReadRecentDiagnostics(string? activeLogPath, IReadOnlyList<string> identifiers)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(activeLogPath))
        {
            AppendLog(builder, activeLogPath + ".1", "winmonitor.log.1", identifiers);
            AppendLog(builder, activeLogPath, "winmonitor.log", identifiers);
        }
        if (builder.Length == 0)
            return "[No diagnostic log was available when this bundle was created.]" + Environment.NewLine;

        string text = builder.ToString();
        if (text.Length <= MaxRecentDiagnosticChars) return text;
        // Cut only what is already redacted, and at a line break: cutting the raw log could remove
        // the drive prefix that identifies a path and ship the rest of it.
        int start = text.IndexOf('\n', text.Length - MaxRecentDiagnosticChars) + 1;
        return "[Earlier diagnostic lines omitted.]" + Environment.NewLine + text[start..];
    }

    private static void AppendLog(StringBuilder builder, string path, string label, IReadOnlyList<string> identifiers)
    {
        if (!File.Exists(path)) return;
        builder.Append("=== ").Append(label).AppendLine(" ===");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
                if (line.Length > 0) builder.AppendLine(ShareableLine(line, identifiers));
        }
        catch (Exception ex)
        {
            builder.Append("[Log unavailable: ").Append(ex.GetType().Name).AppendLine("]");
        }
    }

    /// <summary>Reduces one log record to what may leave the machine.</summary>
    private static string ShareableLine(string line, IReadOnlyList<string> identifiers)
    {
        Match match = LogLinePattern.Match(line);
        if (!match.Success) return "[Unrecognized line withheld.]";

        string category = match.Groups["category"].Value;
        string message = match.Groups["message"].Value;
        if (EmbeddedRecordPattern.IsMatch(message)) return "[Unrecognized line withheld.]";
        string prefix = match.Groups["stamp"].Value + " [" + category + "] ";
        if (ShareableLogCategories.Contains(category)) return prefix + Redact(message, identifiers);

        // Support needs to know that a throttle or alert happened, and that word is from a fixed set.
        string? kind = Array.Find(Enum.GetNames<ThermalEventKind>(),
            name => message.StartsWith(name, StringComparison.Ordinal));
        return prefix + (kind is null ? "<withheld>" : kind + " <withheld>");
    }

    private static string BuildReadme()
    {
        return """
            WinMonitor de-identified diagnostic bundle

            This ZIP was created for customer support and engineering troubleshooting.

            Included:
            - WinMonitor/runtime versions and a non-identifying settings summary
            - Sensor capabilities aggregated by category and quantity
            - Polling health, failure reason and session-history health
            - The recent rolling diagnostic log after automatic redaction: start, stop, sleep and
              hardware events with local times, battery health, capacity and cycle count, error text,
              and the CPU speed, load and power recorded with a suspected power-supply limit

            Excluded by design:
            - Raw config.json, crash.log, CSV history and all other sensor values
            - Sensor IDs/names, hardware names, profile names and user labels
            - Window positions, custom sound paths and other free-form setting values
            - The sensor, reading and foreground application of thermal events (only the time and
              the kind of event stay)

            Automatic redaction removes common paths, user/machine/domain names, IPv4 and MAC
            addresses, emails, GUIDs and labeled serial/service-tag values. Because exception
            messages can contain arbitrary third-party text, review the files before sharing
            when your organization has stricter data-handling requirements.
            """ + Environment.NewLine;
    }

    private sealed record BundleDocument(
        int BundleFormatVersion,
        DateTime CreatedUtc,
        PrivacySummary Privacy,
        ApplicationSummary Application,
        RuntimeSummary Runtime,
        SettingsSummary Settings,
        SensorCapabilitySummary SensorCapabilities,
        DiagnosticSummary Diagnostics);

    private sealed record PrivacySummary(bool DefaultRedactionApplied, string[] Excluded, string[] Redacted);
    private sealed record ApplicationSummary(string Version, int ConfigSchemaVersion, bool PortableMode);
    private sealed record RuntimeSummary(
        string Framework,
        string RuntimeVersion,
        string OsVersion,
        string OsArchitecture,
        string ProcessArchitecture);
    private sealed record SettingsSummary(
        string Language,
        string TemperatureUnit,
        int PollIntervalMs,
        bool BatteryAdaptivePolling,
        int BatteryPollMultiplier,
        int EcReadEveryNTicks,
        bool ShowPerCoreTemperatures,
        bool FlagStaticThermalZones,
        bool StartWithWindows,
        int StartupDelaySeconds,
        bool StartMinimized,
        bool BackgroundLoggingEnabled,
        int BackgroundLoggingIntervalSeconds,
        int BackgroundLoggingRetentionDays,
        bool CpuThrottleIndicatorEnabled,
        int CpuThrottleSustainSeconds,
        bool PowerLimitDetectionEnabled,
        bool EcMonitoringEnabled,
        int EnabledEcSensorCount,
        int ProfileCount,
        int ActiveTrayIconCount,
        int SensorOverrideCount,
        int HiddenSensorCount,
        int RenamedSensorCount,
        int CustomThresholdCount,
        int AlertEnabledOverrideCount);
    private sealed record SensorCapabilitySummary(
        int DescriptorCount,
        bool IsElevated,
        bool CpuTelemetryAvailable,
        bool PawnIoDetected,
        string? PawnIoVersion,
        CapabilityEntry[] Capabilities);
    private sealed record CapabilityEntry(string Category, string Quantity, int DetectedCount, int ReportingCount);
    private sealed record DiagnosticSummary(
        bool ServiceRunning,
        long SuccessfulPollCount,
        long FailedPollCount,
        long NodeUpdateFailureCount,
        DateTime? LastSuccessfulPollUtc,
        DateTime? LastFailureUtc,
        long LastPollDurationMs,
        int LastSnapshotCount,
        string? FailureReason,
        long SessionHistoryBytes,
        bool SessionHistoryTruncated,
        bool SessionHistoryFaulted);
}
