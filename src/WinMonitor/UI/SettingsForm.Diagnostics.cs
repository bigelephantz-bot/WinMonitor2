using System.Diagnostics;
using System.Globalization;
using System.Text;
using WinMonitor.Core;
using WinMonitor.Localization;

namespace WinMonitor.UI;

public sealed partial class SettingsForm
{
    private System.Windows.Forms.Timer? _diagnosticsTimer;
    private TextBox? _diagnosticsText;
    private Button? _diagnosticBundleButton;

    /// <summary>
    /// Builds a read-only support view. It deliberately reads the live service rather than the
    /// Settings draft: polling health must remain accurate even while the user has edits pending.
    /// </summary>
    private TabPage BuildDiagnosticsTab()
    {
        var page = NewTabPage(Loc.T("set.tab.diagnostics"));
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(14),
        };
        // Without this, the hint's one-line width would widen the column beyond the window.
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var hint = new Label
        {
            Text = Loc.T("set.diag.hint"),
            AutoSize = true,
            Dock = DockStyle.Fill,
            Margin = new Padding(0, 0, 0, 10),
            ForeColor = Theme.SubtleText,
        };
        _diagnosticsText = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            WordWrap = true, // a horizontal scroll position would be lost on every refresh
            BorderStyle = BorderStyle.FixedSingle,
            Font = SystemFonts.MessageBoxFont,
            TabStop = false,
        };
        ApplyInputTheme(_diagnosticsText);

        var copy = new Button
        {
            Text = Loc.T("set.diag.copy"),
            AutoSize = true,
            Margin = new Padding(0, 10, 8, 0),
        };
        copy.Click += (_, _) => CopyDiagnostics();

        _diagnosticBundleButton = new Button
        {
            Text = Loc.T("set.diag.export_bundle"),
            AutoSize = true,
            Margin = new Padding(0, 10, 8, 0),
        };
        _diagnosticBundleButton.Click += (_, _) => ExportDiagnosticBundle();

        var openLog = new Button
        {
            Text = Loc.T("set.diag.open_log"),
            AutoSize = true,
            Margin = new Padding(0, 10, 8, 0),
        };
        openLog.Click += (_, _) => OpenDiagnosticLog();

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0),
        };
        actions.Controls.Add(_diagnosticBundleButton);
        actions.Controls.Add(copy);
        actions.Controls.Add(openLog);

        SetOptionToolTip("tip.diagnostics.hint", hint, _diagnosticsText);
        SetOptionToolTip("tip.diagnostics.export_bundle", _diagnosticBundleButton);
        SetOptionToolTip("tip.diagnostics.copy", copy);
        SetOptionToolTip("tip.diagnostics.open_log", openLog);
        layout.Controls.Add(hint, 0, 0);
        layout.Controls.Add(_diagnosticsText, 0, 1);
        layout.Controls.Add(actions, 0, 2);
        page.Controls.Add(layout);

        EnsureDiagnosticsTimer();
        LoadDiagnosticsTab();
        return page;
    }

    private void EnsureDiagnosticsTimer()
    {
        if (_diagnosticsTimer is not null) return;
        _diagnosticsTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _diagnosticsTimer.Tick += (_, _) =>
        {
            if (!IsDisposed && _tabs.SelectedTab == _pageDiagnostics)
                LoadDiagnosticsTab();
        };
        _diagnosticsTimer.Start();
    }

    private void DisposeDiagnosticsTimer()
    {
        _diagnosticsTimer?.Stop();
        _diagnosticsTimer?.Dispose();
        _diagnosticsTimer = null;
    }

    private void LoadDiagnosticsTab()
    {
        if (_diagnosticsText is null || _diagnosticsText.IsDisposed) return;

        SensorHealthSnapshot health = _ctx.Sensors.GetHealthSnapshot();
        var sb = new StringBuilder(512);
        sb.Append(Loc.T("set.diag.status")).Append(": ")
            .Append(Loc.T(health.IsRunning ? "set.diag.running" : "set.diag.stopped")).AppendLine();
        sb.Append(Loc.T("set.diag.successful_polls")).Append(": ")
            .Append(health.SuccessfulPollCount.ToString("N0", CultureInfo.CurrentCulture)).AppendLine();
        sb.Append(Loc.T("set.diag.failed_polls")).Append(": ")
            .Append(health.FailedPollCount.ToString("N0", CultureInfo.CurrentCulture)).AppendLine();
        sb.Append(Loc.T("set.diag.node_failures")).Append(": ")
            .Append(health.NodeUpdateFailureCount.ToString("N0", CultureInfo.CurrentCulture)).AppendLine();
        sb.Append(Loc.T("set.diag.last_poll")).Append(": ")
            .Append(health.LastPollDurationMs.ToString("N0", CultureInfo.CurrentCulture))
            .Append(' ').Append(Loc.T("set.diag.milliseconds")).AppendLine();
        sb.Append(Loc.T("set.diag.last_snapshot")).Append(": ")
            .Append(health.LastSnapshotCount.ToString("N0", CultureInfo.CurrentCulture)).AppendLine();
        sb.Append(Loc.T("set.diag.descriptors")).Append(": ")
            .Append(health.DescriptorCount.ToString("N0", CultureInfo.CurrentCulture)).AppendLine();
        sb.Append(Loc.T("set.diag.last_success")).Append(": ")
            .Append(FormatDiagnosticTime(health.LastSuccessfulPollUtc)).AppendLine();
        sb.Append(Loc.T("set.diag.last_failure")).Append(": ")
            .Append(FormatDiagnosticTime(health.LastFailureUtc)).AppendLine();
        sb.Append(Loc.T("set.diag.failure_detail")).Append(": ")
            .Append(string.IsNullOrWhiteSpace(health.LastFailure) ? Loc.T("set.diag.none") : health.LastFailure).AppendLine();
        sb.AppendLine();
        sb.Append(Loc.T("set.diag.elevation")).Append(": ")
            .Append(Loc.T(_ctx.Sensors.IsElevated ? "set.diag.available" : "set.diag.unavailable")).AppendLine();
        sb.Append(Loc.T("set.diag.cpu_telemetry")).Append(": ")
            .Append(Loc.T(_ctx.Sensors.CpuTelemetryAvailable ? "set.diag.available" : "set.diag.unavailable")).AppendLine();
        sb.Append(Loc.T("set.diag.pawnio")).Append(": ")
            .Append(_ctx.Sensors.PawnIoDetected
                ? _ctx.Sensors.PawnIoVersion?.ToString() ?? Loc.T("set.diag.available")
                : Loc.T("set.diag.unavailable")).AppendLine();

        // Startup timings: the cold-start optimizations were reasoned about, never measured.
        if (StartupTimeline.TotalMs > 0)
        {
            sb.AppendLine();
            sb.Append(Loc.T("set.diag.startup")).Append(": ")
              .Append(StartupTimeline.TotalMs.ToString("N0", CultureInfo.CurrentCulture)).Append(" ms");
            if (StartupTimeline.ProcessStartOffsetMs > 0)
                sb.Append(" (+").Append(StartupTimeline.ProcessStartOffsetMs.ToString("N0", CultureInfo.CurrentCulture))
                  .Append(" ms ").Append(Loc.T("set.diag.before_main")).Append(')');
            sb.AppendLine();
            sb.Append("  ").Append(StartupTimeline.Describe()).AppendLine();
        }

        // Battery health, once the background powercfg report has landed.
        if (BatteryReport.Current is { HealthFraction: { } fraction } battery)
        {
            sb.AppendLine();
            sb.Append(Loc.T("set.diag.battery_health")).Append(": ")
              .Append(fraction.ToString("P1", CultureInfo.CurrentCulture))
              .Append("  (").Append(battery.DesignWh.ToString("0.0", CultureInfo.CurrentCulture))
              .Append(" Wh -> ").Append(battery.FullChargeWh.ToString("0.0", CultureInfo.CurrentCulture)).Append(" Wh");
            if (battery.HasCycleCount)
                sb.Append(", ").Append(battery.CycleCount.ToString("N0", CultureInfo.CurrentCulture))
                  .Append(' ').Append(Loc.T("set.diag.cycles"));
            sb.Append(')').AppendLine();
        }

        // Thermal events: what was running when it got hot, which a toast cannot answer later.
        string events = ThermalEventLog.Describe(12);
        sb.AppendLine();
        sb.Append(Loc.T("set.diag.events")).Append(':').AppendLine();
        sb.Append(events.Length > 0 ? events : "  " + Loc.T("set.diag.no_events") + Environment.NewLine);

        // Session spool: an export silently missing its newest rows is otherwise invisible.
        long spoolBytes = _ctx.Stats.SessionHistoryBytes;
        sb.Append(Loc.T("set.diag.history_size")).Append(": ")
            .Append((spoolBytes / (1024.0 * 1024.0)).ToString("N1", CultureInfo.CurrentCulture))
            .Append(" MB");
        if (_ctx.Stats.SessionHistoryFaulted)
            sb.Append("  ").Append(Loc.T("set.diag.history_faulted"));
        if (_ctx.Stats.SessionHistoryTruncated)
            sb.Append("  ").Append(Loc.T("set.diag.history_truncated"));

        string text = sb.ToString();
        if (!string.Equals(_diagnosticsText.Text, text, StringComparison.Ordinal))
            _diagnosticsText.Text = text;
    }

    private static string FormatDiagnosticTime(DateTime? utc)
        => utc is { } value
            ? value.ToLocalTime().ToString("G", CultureInfo.CurrentCulture)
            : Loc.T("set.diag.never");

    private void CopyDiagnostics()
    {
        if (_diagnosticsText is null || _diagnosticsText.TextLength == 0) return;
        try { Clipboard.SetText(_diagnosticsText.Text); }
        catch { /* Clipboard can be temporarily unavailable in a remote session. */ }
    }

    private async void ExportDiagnosticBundle()
    {
        using var dialog = new SaveFileDialog
        {
            Title = Loc.T("set.diag.export_bundle_title"),
            Filter = Loc.T("set.diag.export_bundle_filter"),
            DefaultExt = "zip",
            AddExtension = true,
            OverwritePrompt = true,
            FileName = "WinMonitor-support-"
                + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".zip",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;

        if (_diagnosticBundleButton is not null) _diagnosticBundleButton.Enabled = false;
        try
        {
            // Captured here because the UI thread owns the config collections, and from the live
            // config rather than the draft: the bundle describes what is running, not pending edits.
            DiagnosticBundleSnapshot snapshot = DiagnosticBundleExporter.Capture(
                _ctx.Config,
                _ctx.Sensors.Descriptors,
                _ctx.Stats.GetLatestValue,
                _ctx.Sensors.GetHealthSnapshot(),
                _ctx.Sensors.IsElevated,
                _ctx.Sensors.CpuTelemetryAvailable,
                _ctx.Sensors.PawnIoDetected,
                _ctx.Sensors.PawnIoVersion,
                _ctx.Stats.SessionHistoryBytes,
                _ctx.Stats.SessionHistoryTruncated,
                _ctx.Stats.SessionHistoryFaulted,
                Diag.LogPath);
            string path = await _ctx.ExportDiagnosticBundleAsync(dialog.FileName, snapshot);
            if (IsDisposed || Disposing) return;
            MessageBox.Show(this, Loc.F("set.diag.export_bundle_done", path), Loc.T("app.name"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            Diag.Log("export", "Diagnostic bundle export failed", ex);
            if (!IsDisposed && !Disposing)
                MessageBox.Show(this, ex.Message, Loc.T("common.error"),
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (_diagnosticBundleButton is { IsDisposed: false })
                _diagnosticBundleButton.Enabled = true;
        }
    }

    /// <summary>Opens the rolling breadcrumb log — the record that survives sleep and crashes.</summary>
    private void OpenDiagnosticLog()
    {
        string? path = Diag.LogPath;
        if (path is null || !File.Exists(path))
        {
            MessageBox.Show(this, Loc.T("set.diag.no_log"), Loc.T("app.name"),
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Loc.T("common.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

}
