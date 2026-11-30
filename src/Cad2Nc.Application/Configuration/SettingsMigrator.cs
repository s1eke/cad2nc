using System.Text.Json;
using System.Text.Json.Nodes;
using Cad2Nc.Core;

namespace Cad2Nc.Application;

/// <summary>
/// Explicit migration helper for persisted user settings (<c>settings.json</c>).
/// Upgrades legacy configuration payloads that omit fields added in newer releases
/// without weakening strict validation for corrupted values or portable v3 files.
/// </summary>
public static class SettingsMigrator
{
    public const int CurrentSettingsSchemaVersion = 1;

    /// <summary>
    /// Reads a configuration element from <c>settings.json</c>. When strict v3 reading succeeds,
    /// <paramref name="migrated"/> is <c>false</c>. When only known newly introduced schema fields
    /// are missing (for example <c>prioritizePartStability</c> from pre-2.7 presets), fills their
    /// documented defaults and validates the resulting configuration strictly.
    /// </summary>
    public static ConversionConfig ReadOrMigrateConfig(JsonElement element, out bool migrated)
    {
        try
        {
            migrated = false;
            return ParameterConfigurationStorage.ReadCompleteConfig(element);
        }
        catch (InvalidDataException)
        {
            if (TryUpgradeLegacyConfig(element, out var upgraded))
            {
                migrated = true;
                return upgraded;
            }
            throw;
        }
    }

    private static bool TryUpgradeLegacyConfig(JsonElement element, out ConversionConfig config)
    {
        config = null!;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (JsonNode.Parse(element.GetRawText()) is not JsonObject root) return false;

        var changed = false;

        var profile = MachineProfile.LncRouter;
        if (TryGetObjectProperty(root, "machine", out var machineObj) &&
            TryGetStringProperty(machineObj, "profile", out var profileText) &&
            Enum.TryParse<MachineProfile>(profileText, ignoreCase: true, out var parsedProfile))
        {
            profile = parsedProfile;
        }

        var profileDefaults = ConfigurationDefaults.ForProfile(profile);

        if (TryGetObjectProperty(root, "machining", out var machiningObj))
        {
            // Fields added in later schema revisions (e.g. v2.6 -> v2.7) receive explicit documented defaults.
            changed |= EnsureMissingField(machiningObj, "prioritizePartStability", () => JsonValue.Create(true));
            changed |= EnsureMissingField(machiningObj, "maxStepDown", () => JsonValue.Create(profileDefaults.Machining.MaxStepDown));
            changed |= EnsureMissingField(machiningObj, "leaveSkin", () => JsonValue.Create(profileDefaults.Machining.LeaveSkin));
            changed |= EnsureMissingField(machiningObj, "layeredCutting", () => JsonValue.Create(profileDefaults.Machining.LayeredCutting));
        }

        if (!changed) return false;

        try
        {
            using var upgradedDoc = JsonDocument.Parse(root.ToJsonString());
            config = ParameterConfigurationStorage.ReadCompleteConfig(upgradedDoc.RootElement);
            return true;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidDataException)
        {
            return false;
        }
    }

    private static bool TryGetObjectProperty(JsonObject obj, string name, out JsonObject child)
    {
        foreach (var pair in obj)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase) && pair.Value is JsonObject found)
            {
                child = found;
                return true;
            }
        }
        child = null!;
        return false;
    }

    private static bool TryGetStringProperty(JsonObject obj, string name, out string value)
    {
        foreach (var pair in obj)
        {
            if (pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                pair.Value is JsonValue jsonValue &&
                jsonValue.TryGetValue<string>(out var text))
            {
                value = text;
                return true;
            }
        }
        value = "";
        return false;
    }

    private static bool EnsureMissingField(JsonObject obj, string fieldName, Func<JsonNode?> defaultFactory)
    {
        foreach (var pair in obj)
            if (pair.Key.Equals(fieldName, StringComparison.OrdinalIgnoreCase))
                return false;

        obj[fieldName] = defaultFactory();
        return true;
    }
}
