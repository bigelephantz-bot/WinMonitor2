using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WinMonitor.Config;

/// <summary>
/// An isolated settings transaction. Draft edits never mutate live objects; applying constructs a
/// new merged configuration so the caller can persist it before publishing it to running services.
/// </summary>
public sealed class SettingsDraft
{
    // What an override with nothing set looks like. Both windows delete such entries, so in the
    // merge "no entry" and "an empty entry" have to mean the same.
    private static readonly JsonNode EmptyOverride = JsonSerializer.SerializeToNode(new SensorOverride())!;

    private string _baselineJson;
    // Draft profiles that the saved configuration knows under another name, or not at all (null).
    // Every other profile of the draft is the saved one with the same name.
    private readonly Dictionary<string, string?> _savedNames = new(StringComparer.Ordinal);
    public AppConfig Draft { get; private set; }

    public SettingsDraft(AppConfig live)
    {
        _baselineJson = JsonSerializer.Serialize(live);
        Draft = Deserialize(_baselineJson);
    }

    public bool Rebase(AppConfig live)
    {
        string liveJson = JsonSerializer.Serialize(live);
        if (string.Equals(liveJson, _baselineJson, StringComparison.Ordinal)) return false;
        Draft = MergeWith(JsonNode.Parse(liveJson)) ?? Deserialize(liveJson);
        _baselineJson = liveJson;
        return true;
    }

    public AppConfig BuildMergedConfig(AppConfig live)
        => MergeWith(JsonSerializer.SerializeToNode(live)) ?? Deserialize(_baselineJson);

    public void Reset(AppConfig live)
    {
        _baselineJson = JsonSerializer.Serialize(live);
        _savedNames.Clear();
        Draft = Deserialize(_baselineJson);
    }

    public void RestoreDefaults()
    {
        _savedNames.Clear();
        Draft = new AppConfig();
        // The fan mapping of a known machine is one of its defaults. ConfigStore.Load adds it under
        // the same condition; without it here the fan would be gone until the next start.
        if (!ConfigStore.IsLoadedFromNewerSchema) KnownEcProfiles.ApplyOnce(Draft.Ec);
    }

    // Profiles merge by name. The next three methods keep track of which saved profile a draft profile
    // is, because names are changed and used again: without that, a renamed profile would lose what
    // the main window changes in it meanwhile, and a new one could inherit the changes of another.

    public void AddProfile(Profile profile)
    {
        Draft.Profiles.Add(profile);
        _savedNames[profile.Name] = null;
    }

    public void RemoveProfile(Profile profile)
    {
        Draft.Profiles.Remove(profile);
        _savedNames.Remove(profile.Name);
    }

    public void RenameProfile(Profile profile, string newName)
    {
        if (!_savedNames.Remove(profile.Name, out string? savedName)) savedName = profile.Name;
        if (Draft.ActiveProfile == profile.Name) Draft.ActiveProfile = newName;
        profile.Name = newName;
        if (savedName != newName) _savedNames[newName] = savedName;
    }

    private AppConfig? MergeWith(JsonNode? live)
        => MergeDraftNode(WithDraftNames(JsonNode.Parse(_baselineJson)), JsonSerializer.SerializeToNode(Draft),
            WithDraftNames(live), null)?.Deserialize<AppConfig>();

    /// <summary>
    /// Shows a saved configuration under the draft's profile names, so that a renamed profile meets
    /// its own counterpart in the merge and the rename does not count as a change of the active one.
    /// </summary>
    private JsonNode? WithDraftNames(JsonNode? config)
    {
        if (_savedNames.Count == 0 || config is not JsonObject root) return config;

        string? DraftName(JsonNode? savedName)
        {
            if (savedName?.GetValue<string>() is not { } name) return null;
            foreach (var pair in _savedNames)
                if (string.Equals(pair.Value, name, StringComparison.Ordinal)) return pair.Key;
            return null;
        }

        if (DraftName(root[nameof(AppConfig.ActiveProfile)]) is { } active)
            root[nameof(AppConfig.ActiveProfile)] = active;
        if (root[nameof(AppConfig.Profiles)] is not JsonArray profiles) return root;
        for (int i = profiles.Count - 1; i >= 0; i--)
        {
            if (profiles[i] is not JsonObject profile) continue;
            JsonNode? name = profile[nameof(Profile.Name)];
            if (DraftName(name) is { } draftName) profile[nameof(Profile.Name)] = draftName;
            // The draft deleted this one and uses its name for another profile.
            else if (name is not null && _savedNames.ContainsKey(name.GetValue<string>())) profiles.RemoveAt(i);
        }
        return root;
    }

    private static AppConfig Deserialize(string json)
        => JsonSerializer.Deserialize<AppConfig>(json) ?? new AppConfig();

    internal static JsonNode? MergeDraftNode(JsonNode? baseline, JsonNode? draft, JsonNode? live, string? propertyName)
    {
        if (JsonNode.DeepEquals(draft, baseline)) return live?.DeepClone();
        if (JsonNode.DeepEquals(live, baseline)) return draft?.DeepClone();
        if (JsonNode.DeepEquals(draft, live)) return draft?.DeepClone();

        if (baseline is JsonObject baselineObject && draft is JsonObject draftObject && live is JsonObject liveObject)
        {
            if (propertyName == nameof(AppConfig.SensorOverrides))
                return MergeOverrides(baselineObject, draftObject, liveObject);

            var result = new JsonObject();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in baselineObject) names.Add(pair.Key);
            foreach (var pair in draftObject) names.Add(pair.Key);
            foreach (var pair in liveObject) names.Add(pair.Key);
            foreach (string name in names)
            {
                baselineObject.TryGetPropertyValue(name, out JsonNode? baselineValue);
                draftObject.TryGetPropertyValue(name, out JsonNode? draftValue);
                liveObject.TryGetPropertyValue(name, out JsonNode? liveValue);
                JsonNode? merged = MergeDraftNode(baselineValue, draftValue, liveValue, name);
                // A key that one side removed stays removed. Writing null instead would leave an
                // entry that every reader of the dictionary dereferences.
                if (merged is null && !(draftObject.ContainsKey(name) && liveObject.ContainsKey(name))) continue;
                result[name] = merged;
            }
            return result;
        }

        if (propertyName == nameof(AppConfig.Profiles)
            && baseline is JsonArray baselineProfiles
            && draft is JsonArray draftProfiles
            && live is JsonArray liveProfiles)
        {
            return MergeProfiles(baselineProfiles, draftProfiles, liveProfiles);
        }

        if (propertyName == nameof(Profile.TrayIcons)
            && baseline is JsonArray baselineIcons
            && draft is JsonArray draftIcons
            && live is JsonArray liveIcons)
        {
            return MergeTrayIcons(baselineIcons, draftIcons, liveIcons);
        }

        // A collection with two concurrent edits has no general item identity. Prefer the draft:
        // applying a list edit must keep its selected order and explicit removals deterministic.
        return draft?.DeepClone();
    }

    /// <summary>
    /// Merges sensor overrides property by property, also when one side has no entry for a sensor.
    /// Unpinning the last property of an override deletes it in the main window; treating that as
    /// "nothing to merge" would bring the pin back when the dialog renamed the same sensor.
    /// </summary>
    private static JsonObject MergeOverrides(JsonObject baseline, JsonObject draft, JsonObject live)
    {
        static JsonNode Entry(JsonObject side, string id)
            => side.TryGetPropertyValue(id, out JsonNode? entry) && entry is not null ? entry : EmptyOverride;

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in baseline) ids.Add(pair.Key);
        foreach (var pair in draft) ids.Add(pair.Key);
        foreach (var pair in live) ids.Add(pair.Key);

        var result = new JsonObject();
        foreach (string id in ids)
        {
            JsonNode? merged = MergeDraftNode(Entry(baseline, id), Entry(draft, id), Entry(live, id), null);
            if (merged is not null && !JsonNode.DeepEquals(merged, EmptyOverride)) result[id] = merged;
        }
        return result;
    }

    /// <summary>
    /// Tray icons need their own rule because they are the one collection edited from two places at
    /// once: this dialog, and the main window's row context menu (which adds or removes a
    /// single-sensor icon on the live config without raising SettingsApplied). Preferring the draft
    /// wholesale means an icon toggled on in the main list vanishes the moment Apply is pressed.
    ///
    /// Identity is the ordered sensor-id set. <see cref="TrayIconConfig"/> carries no persistent id,
    /// and introducing one would mean a config schema bump for a merge edge case; the sensor set
    /// distinguishes every icon that can currently be created outside this dialog. If any of the
    /// three lists contains duplicate keys the set is genuinely ambiguous, so the draft wins as before.
    /// </summary>
    private static JsonArray MergeTrayIcons(JsonArray baseline, JsonArray draft, JsonArray live)
    {
        static string Key(JsonNode? node)
        {
            if (node is not JsonObject icon || icon["SensorIds"] is not JsonArray ids) return "";
            // Length-prefixed so an id containing the separator cannot forge another key.
            var sb = new StringBuilder();
            foreach (JsonNode? id in ids)
            {
                string value = id?.GetValue<string>() ?? "";
                sb.Append(value.Length).Append(':').Append(value).Append('|');
            }
            return sb.ToString();
        }

        static Dictionary<string, JsonObject>? IndexByKey(JsonArray array)
        {
            var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (JsonNode? node in array)
            {
                if (node is not JsonObject icon) continue;
                // Duplicates make the key useless as identity; fall back to the old behavior.
                if (!result.TryAdd(Key(icon), icon)) return null;
            }
            return result;
        }

        Dictionary<string, JsonObject>? baselineByKey = IndexByKey(baseline);
        Dictionary<string, JsonObject>? draftByKey = IndexByKey(draft);
        Dictionary<string, JsonObject>? liveByKey = IndexByKey(live);
        if (baselineByKey is null || draftByKey is null || liveByKey is null) return (JsonArray)draft.DeepClone();

        var merged = new JsonArray();
        foreach (JsonNode? node in draft)
        {
            if (node is not JsonObject draftIcon) continue;
            string key = Key(draftIcon);
            baselineByKey.TryGetValue(key, out JsonObject? baselineIcon);
            bool liveHasIt = liveByKey.TryGetValue(key, out JsonObject? liveIcon);

            // Removed live and untouched here (a row toggled off, or an obsolete sensor pruned):
            // that removal is the newer intent, so honour it instead of resurrecting the icon.
            if (baselineIcon is not null && !liveHasIt && JsonNode.DeepEquals(draftIcon, baselineIcon))
                continue;

            merged.Add(MergeDraftNode(baselineIcon, draftIcon, liveIcon ?? draftIcon,
                nameof(Profile.TrayIcons) + ".item") ?? draftIcon.DeepClone());
        }
        foreach (JsonNode? node in live)
        {
            if (node is not JsonObject liveIcon) continue;
            string key = Key(liveIcon);
            if (draftByKey.ContainsKey(key) || baselineByKey.ContainsKey(key)) continue;
            merged.Add(liveIcon.DeepClone());   // added outside this dialog while it was open
        }
        return merged;
    }

    private static JsonArray MergeProfiles(JsonArray baseline, JsonArray draft, JsonArray live)
    {
        static Dictionary<string, JsonObject> IndexByName(JsonArray array)
        {
            var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            foreach (var node in array)
            {
                if (node is not JsonObject profile) continue;
                string? name = profile["Name"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(name)) result[name] = profile;
            }
            return result;
        }

        var baselineByName = IndexByName(baseline);
        var draftByName = IndexByName(draft);
        var liveByName = IndexByName(live);
        var result = new JsonArray();

        // The draft's ordering is intentional. Retain profiles independently added outside this
        // dialog after it, so a concurrent profile action does not vanish on Apply.
        foreach (var node in draft)
        {
            if (node is not JsonObject draftProfile) continue;
            string? name = draftProfile["Name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;
            baselineByName.TryGetValue(name, out var baselineProfile);
            liveByName.TryGetValue(name, out var liveProfile);
            result.Add(MergeDraftNode(baselineProfile, draftProfile, liveProfile, nameof(AppConfig.Profiles)));
        }
        foreach (var node in live)
        {
            if (node is not JsonObject liveProfile) continue;
            string? name = liveProfile["Name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name) || draftByName.ContainsKey(name)) continue;
            // A draft deletion of an existing profile is explicit; retain only genuinely new live profiles.
            if (!baselineByName.ContainsKey(name)) result.Add(liveProfile.DeepClone());
        }
        return result;
    }

}
