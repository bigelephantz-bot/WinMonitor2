using System.Reflection;
using System.Text.Json;
using WinMonitor.Config;
using WinMonitor.Core;

namespace WinMonitor.Tests;

internal static class AppLifecycleTests
{
    private static EcConfig FanConfig() => new()
    {
        Enabled = true,
        Sensors = new List<EcSensorDef>
        {
            new() { Register = 0xB0, Kind = EcValueKind.RpmDirect, Quantity = SensorQuantity.Fan, Name = "Fan" },
        },
    };

    public static void EcSettingsPublication()
    {
        Action<EcSensorDef>[] edits =
        {
            s => s.Scale = 2f, s => s.Offset = 5f, s => s.BigEndian = true,
            s => s.Divisor = 12345f, s => s.Enabled = false, s => s.Register = 0xB2,
            s => s.Kind = EcValueKind.Word, s => s.Quantity = SensorQuantity.Temperature,
            s => s.Name = "Renamed", s => s.NameKey = "ec.default_name",
        };
        foreach (Action<EcSensorDef> edit in edits)
        {
            EcConfig live = FanConfig();
            EcConfig? published = null;
            int calls = 0;
            var publisher = new EcSettingsPublisher(live, value => { published = value; calls++; });
            Check.True(!publisher.Apply(live.Clone()), "An identical EC definition should not force a rescan.");
            edit(live.Sensors[0]);
            Check.True(publisher.Apply(live), "Every changed EC field must reach the runtime publisher.");
            Check.Equal(1, calls, "Each changed definition should publish exactly once.");
            Check.Equal(JsonSerializer.Serialize(live), JsonSerializer.Serialize(published),
                "The runtime must receive the complete definition, not a subset of fields.");
            Check.True(!ReferenceEquals(live.Sensors[0], published!.Sensors[0]),
                "The runtime publication must not alias UI-owned sensor definitions.");
            Check.True(!publisher.Apply(live), "An already applied definition must be a no-op.");
        }

        EcConfig config = FanConfig();
        int attempts = 0;
        var retry = new EcSettingsPublisher(config, _ =>
        {
            if (++attempts == 1) throw new IOException("simulated publication failure");
        });
        config.Sensors[0].Scale = 3f;
        bool threw = false;
        try { retry.Apply(config); } catch (IOException) { threw = true; }
        Check.True(threw && retry.Apply(config), "Failed publication must not advance the accepted baseline.");
        Check.Equal(2, attempts, "A failed publication must be retried.");

        string key = config.Sensors[0].MeasurementKey;
        config.Sensors[0].Name = "Cosmetic";
        Check.Equal(key, config.Sensors[0].MeasurementKey, "A label edit must not split measurement history.");
        config.Sensors[0].Scale = 4f;
        Check.True(key != config.Sensors[0].MeasurementKey, "A calibration edit must split measurement history.");
        Check.True(!JsonSerializer.Serialize(config).Contains("MeasurementKey", StringComparison.Ordinal),
            "Runtime history identity must not change the persisted config schema.");
    }

    public static void SettingsDraftTransaction()
    {
        var live = new AppConfig { Ec = FanConfig() };
        live.Active.TrayIcons.Clear();
        live.Active.TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { "A" } });
        var transaction = new SettingsDraft(live);
        transaction.Draft.Ec.Sensors[0].Scale = 2f;
        transaction.Draft.Active.TrayIcons[0].Bold = true;
        live.Language = "zh-TW";
        live.Active.TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { "B" } });
        Check.Equal(1f, live.Ec.Sensors[0].Scale, "Draft edits must not touch the live EC definitions.");
        Check.True(transaction.Rebase(live), "Independent live edits should rebase an open draft.");

        AppConfig candidate = transaction.BuildMergedConfig(live);
        Check.Equal(2f, candidate.Ec.Sensors[0].Scale, "Apply should include the draft's calibration.");
        Check.Equal("zh-TW", candidate.Language, "Apply must retain an unrelated live language change.");
        Check.Equal(2, candidate.Active.TrayIcons.Count, "Apply must retain the live-added tray icon.");
        Check.True(candidate.Active.TrayIcons[0].Bold, "Apply must retain the draft's icon style.");
        candidate.Ec.Sensors[0].Scale = 9f;
        Check.Equal(1f, live.Ec.Sensors[0].Scale, "An uncommitted candidate must remain isolated.");

        transaction.Reset(live); // Cancel discards the draft without a publication callback.
        Check.Equal(1f, transaction.Draft.Ec.Sensors[0].Scale, "Cancel must discard pending calibration.");
        transaction.RestoreDefaults();
        Check.Equal(1, live.Ec.Sensors.Count, "Restoring draft defaults must not erase live mappings.");
        transaction.Reset(live);
        Check.Equal(2, transaction.Draft.Active.TrayIcons.Count, "Cancel must retain independent live tray changes.");
    }

    /// <summary>
    /// Both windows delete an override once nothing is set in it. While Settings is open, the other
    /// window may change another sensor, or another property of the same one.
    /// </summary>
    public static void RemovedOverridesMerge()
    {
        AppConfig Live(params (string Id, SensorOverride Entry)[] overrides)
        {
            var config = new AppConfig();
            foreach ((string id, SensorOverride entry) in overrides) config.SensorOverrides[id] = entry;
            return config;
        }

        // Removed in the dialog, another sensor changed outside, and the other way round.
        foreach (bool removedInDraft in new[] { true, false })
        {
            AppConfig live = Live(("A", new SensorOverride { Hidden = true }), ("B", new SensorOverride { Pinned = true }));
            var transaction = new SettingsDraft(live);
            (removedInDraft ? transaction.Draft : live).SensorOverrides.Remove("A");
            (removedInDraft ? live : transaction.Draft).SensorOverrides["B"].Rename = "Changed";
            live.Language = "zh-TW"; // something else for the rebase to notice
            transaction.Rebase(live);
            Check.True(!transaction.Draft.SensorOverrides.ContainsKey("A")
                       && transaction.Draft.SensorOverrides["B"] is { Rename: "Changed", Pinned: true },
                "A removed override must be gone, not null (removed in the dialog: " + removedInDraft + ").");
            Check.True(!transaction.BuildMergedConfig(live).SensorOverrides.ContainsKey("A"),
                "Apply must not bring a removed override back.");
        }

        // Renamed in the dialog, unpinned outside: the unpin deleted the whole entry there.
        AppConfig unpinned = Live(("A", new SensorOverride { Pinned = true }));
        var rename = new SettingsDraft(unpinned);
        rename.Draft.SensorOverrides["A"].Rename = "CPU";
        unpinned.SensorOverrides.Remove("A");
        Check.True(rename.BuildMergedConfig(unpinned).SensorOverrides["A"] is { Rename: "CPU", Pinned: false },
            "The rename must be applied without undoing the unpin.");

        // Rename cleared in the dialog, pinned outside.
        AppConfig pinned = Live(("A", new SensorOverride { Rename = "CPU" }));
        var clear = new SettingsDraft(pinned);
        clear.Draft.SensorOverrides.Remove("A");
        pinned.SensorOverrides["A"].Pinned = true;
        Check.True(clear.BuildMergedConfig(pinned).SensorOverrides["A"] is { Rename: null, Pinned: true },
            "Clearing the rename must not lose the pin.");

        // The thresholds of a profile are a dictionary of the same kind.
        AppConfig thresholds = Live();
        thresholds.Active.ThresholdOverrides["A"] = new Thresholds();
        thresholds.Active.ThresholdOverrides["B"] = new Thresholds();
        var limits = new SettingsDraft(thresholds);
        limits.Draft.Active.ThresholdOverrides.Remove("A");
        thresholds.Active.ThresholdOverrides["B"]!.Red = 77;
        AppConfig merged = limits.BuildMergedConfig(thresholds);
        Check.True(!merged.Active.ThresholdOverrides.ContainsKey("A") && merged.Active.ThresholdOverrides["B"]!.Red == 77,
            "A removed threshold must be gone as well, and the other change must stay.");

        // Both removed their part: nothing is left to keep.
        AppConfig both = Live(("A", new SensorOverride { Rename = "CPU", Pinned = true }));
        var last = new SettingsDraft(both);
        last.Draft.SensorOverrides["A"].Rename = null;
        both.SensorOverrides["A"].Pinned = false;
        Check.Equal(0, last.BuildMergedConfig(both).SensorOverrides.Count, "An empty override should not be stored.");
    }

    /// <summary>The main window can add tray icons and switch profiles while the dialog renames one.</summary>
    public static void RenamedProfileKeepsLiveChanges()
    {
        static Profile WithIcon(string name, string sensor)
        {
            Profile profile = Profile.CreateDefault(name);
            profile.TrayIcons.Clear();
            profile.TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { sensor } });
            return profile;
        }
        static string Describe(AppConfig config) => config.ActiveProfile + ": " + string.Join(", ", config.Profiles
            .Select(p => p.Name + "[" + string.Join("+", p.TrayIcons.SelectMany(t => t.SensorIds)) + "]"));

        var live = new AppConfig { ActiveProfile = "Work", Profiles = new() { WithIcon("Work", "A"), WithIcon("Home", "X") } };
        var transaction = new SettingsDraft(live);
        Profile Named(string name) => transaction.Draft.Profiles.Single(p => p.Name == name);
        transaction.RenameProfile(transaction.Draft.Profiles[0], "Daily");
        live.Profiles[0].TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { "B" } });
        Check.Equal("Daily: Daily[A+B], Home[X]", Describe(transaction.BuildMergedConfig(live)),
            "The icon added in the main window belongs to the renamed profile.");

        transaction.Rebase(live); // the dialog regains the focus
        transaction.RenameProfile(transaction.Draft.Profiles[0], "Office");
        live.Profiles[0].TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { "C" } });
        live.ActiveProfile = "Home";
        Check.Equal("Home: Office[A+B+C], Home[X]", Describe(transaction.BuildMergedConfig(live)),
            "A second rename must still find the profile, and a rename is no wish to switch profiles.");

        // The old name goes to a new profile, and the name of a deleted profile to a renamed one.
        transaction.Reset(live);
        transaction.RenameProfile(transaction.Draft.Profiles[0], "Daily");
        transaction.AddProfile(WithIcon("Work", "N"));
        transaction.RemoveProfile(Named("Home"));
        transaction.RenameProfile(transaction.Draft.Profiles[0], "Home");
        transaction.Draft.ActiveProfile = "Work";
        live.Profiles[0].TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { "D" } });
        live.Profiles[1].TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { "Y" } });
        Check.Equal("Work: Home[A+B+C+D], Work[N]", Describe(transaction.BuildMergedConfig(live)),
            "Reused names must not mix up the profiles: D was added to the renamed one, Y to the deleted one.");

        // Names that wander between profiles, are deleted and given out again.
        void Sequence(string expected, string why, Action edit)
        {
            live = new AppConfig { ActiveProfile = "Work", Profiles = new() { WithIcon("Work", "A"), WithIcon("Home", "X") } };
            transaction = new SettingsDraft(live);
            edit();
            live.Profiles[0].TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { "W" } });
            live.Profiles[1].TrayIcons.Add(new TrayIconConfig { SensorIds = new List<string> { "H" } });
            transaction.Draft.ActiveProfile = live.ActiveProfile = "";
            Check.Equal(expected, Describe(transaction.BuildMergedConfig(live)).TrimStart(':', ' '), why);
        }
        Sequence("Home[X+H]", "A profile that got its own name back must be recognised.", () =>
        {
            transaction.RenameProfile(Named("Home"), "Tmp");
            transaction.RenameProfile(Named("Work"), "Home");
            transaction.RemoveProfile(Named("Home"));
            transaction.RenameProfile(Named("Tmp"), "Home");
        });
        Sequence("Home[X+H], Daily[N]", "A new profile must not inherit from a deleted one of the same name.", () =>
        {
            transaction.RenameProfile(Named("Work"), "Daily");
            transaction.RemoveProfile(Named("Daily"));
            transaction.AddProfile(WithIcon("Daily", "N"));
        });
        Sequence("Home[X+H], Other[N]", "Nor from a saved one whose name it had for a while.", () =>
        {
            transaction.RemoveProfile(Named("Work"));
            transaction.AddProfile(WithIcon("Work", "N"));
            transaction.RenameProfile(Named("Work"), "Other");
        });
        Sequence("Home[A+W], Work[X+H]", "Two profiles can swap their names.", () =>
        {
            transaction.RenameProfile(Named("Work"), "Tmp");
            transaction.RenameProfile(Named("Home"), "Work");
            transaction.RenameProfile(Named("Tmp"), "Home");
        });

        transaction = new SettingsDraft(live);
        transaction.RenameProfile(transaction.Draft.Profiles[0], "Daily");
        transaction.RenameProfile(transaction.Draft.Profiles[0], "Work");
        Check.Equal(JsonSerializer.Serialize(live), JsonSerializer.Serialize(transaction.BuildMergedConfig(live)),
            "Renaming back should leave nothing to apply.");
    }

    /// <summary>On a laptop with a built-in fan mapping, that mapping is part of the defaults.</summary>
    public static void RestoredDefaultsMatchAFreshStart()
    {
        // Set for the whole process as soon as any check loads a configuration of a newer version.
        FieldInfo newerSchema = typeof(ConfigStore).GetField("_loadedNewerSchema", BindingFlags.Static | BindingFlags.NonPublic)!;
        object? previous = newerSchema.GetValue(null);
        try
        {
            var fresh = new EcConfig();
            KnownEcProfiles.ApplyOnce(fresh);
            var transaction = new SettingsDraft(new AppConfig());
            newerSchema.SetValue(null, false);
            transaction.RestoreDefaults();
            Check.Equal(JsonSerializer.Serialize(fresh), JsonSerializer.Serialize(transaction.Draft.Ec),
                "Restoring the defaults must not remove the built-in fan sensor until the next start.");
            Check.True(transaction.Draft.SensorOverrides.Count == 0 && transaction.Draft.Profiles.Count == 1,
                "Everything else should be back to its default.");

            newerSchema.SetValue(null, true);
            transaction.RestoreDefaults();
            Check.Equal(JsonSerializer.Serialize(new EcConfig()), JsonSerializer.Serialize(transaction.Draft.Ec),
                "Like at startup, a configuration of a newer version gets no mapping from this one.");
        }
        finally { newerSchema.SetValue(null, previous); }
    }

    public static void ExportLifetime()
    {
        var coordinator = new SessionExportCoordinator();
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        using var window = new Form();
        Task<string> task = coordinator.RunAsync(() =>
        {
            entered.Set();
            if (!release.Wait(5000)) throw new TimeoutException("Test export was not released.");
            return "complete.csv";
        });
        try
        {
            Check.True(entered.Wait(5000), "The export should reach the background worker.");
            window.Dispose();
            Check.True(coordinator.IsExportInProgress, "Disposing the initiating window must not lose export state.");
            release.Set();
            Check.Equal("complete.csv", task.GetAwaiter().GetResult(), "The export should finish after its window closes.");
            Check.True(!coordinator.IsExportInProgress, "Worker completion must clear the export state.");
        }
        finally
        {
            release.Set();
            task.GetAwaiter().GetResult();
        }

        bool threw = false;
        try { coordinator.RunAsync(() => throw new IOException("export failed")).GetAwaiter().GetResult(); }
        catch (IOException) { threw = true; }
        Check.True(threw && !coordinator.IsExportInProgress, "A failed export must also clear activity state.");
    }

    public static void DisplayEventWiring()
    {
        var source = new FakeDisplaySource();
        var queued = new Queue<Action>();
        bool metricChanged = false;
        int refreshes = 0, redraws = 0;
        using var subscription = new DisplayMetricsSubscription(queued.Enqueue,
            () => { refreshes++; return metricChanged; }, () => redraws++, source);

        source.Raise();
        Check.Equal(0, refreshes, "A display event must marshal work instead of refreshing on the event thread.");
        queued.Dequeue()();
        Check.Equal(1, refreshes, "A display event must reach the metrics refresh.");
        Check.Equal(0, redraws, "An unchanged size must not rebuild tray icons.");
        metricChanged = true;
        source.Raise();
        queued.Dequeue()();
        Check.Equal(1, redraws, "A changed size must rebuild tray icons through the actual event pipeline.");
        source.Raise();
        subscription.Dispose();
        queued.Dequeue()();
        Check.Equal(1, redraws, "Queued callbacks must not redraw a disposed subscription.");
        source.Raise();
        Check.Equal(0, queued.Count, "Disposal must unsubscribe the display event.");
    }

    private sealed class FakeDisplaySource : IDisplaySettingsSource
    {
        public event EventHandler? Changed;
        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }
}
