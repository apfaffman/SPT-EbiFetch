using System.Text.Json;
using System.Text.Json.Serialization;

namespace EbiFetch.Server.Models;

public static class ModTiers
{
    public const string Enforced = "enforced";
    public const string Optional = "optional";
    public const string Headless = "headless";

    public static readonly IReadOnlySet<string> Valid = new HashSet<string>(StringComparer.Ordinal)
    {
        Enforced,
        Optional,
        Headless
    };

    public static bool IsValid(string? tier) => tier is not null && Valid.Contains(tier);
}

public static class ConfigPolicies
{
    public const string SeedIfMissing = "seed_if_missing";
    public const string Overwrite = "overwrite";

    public static readonly IReadOnlySet<string> Valid = new HashSet<string>(StringComparer.Ordinal)
    {
        SeedIfMissing,
        Overwrite
    };

    public static bool IsValid(string? policy) => policy is not null && Valid.Contains(policy);
}

public static class FileSides
{
    public const string Server = "server";
    public const string Client = "client";

    public static bool IsValid(string? side) => side is Server or Client;
}

public sealed record ManifestDocument
{
    public int SchemaVersion { get; init; } = 1;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public bool StrictPruning { get; init; }
    public bool SyncServerModsToClients { get; init; }
    public bool AutoSyncClientPlugin { get; init; } = true;
    public bool RequireProfileAuthForSync { get; init; }
    public bool ClientLogUploadsEnabled { get; init; }
    public string? LogUploadToken { get; init; }
    public string? DisplayTimeZone { get; init; }
    public List<ClientHelperEntry>? ClientHelpers { get; init; }
    public Dictionary<string, ModEntry> Mods { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

public sealed record ModEntry
{
    public required string Name { get; init; }
    public string Tier { get; init; } = ModTiers.Enforced;
    public bool SyncToHeadless { get; init; }
    public string Version { get; init; } = "0.0.0";
    public bool PinVersion { get; init; }
    public int? ForgeId { get; init; }
    public string? ForgeUrl { get; init; }
    public string Description { get; init; } = string.Empty;
    public string ConfigPolicy { get; init; } = ConfigPolicies.SeedIfMissing;
    public DateTimeOffset? UpdatedAt { get; init; }
    public List<ModFileEntry> Files { get; init; } = [];
}

public sealed record ModFileEntry
{
    public required string RelativePath { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public required string Side { get; init; }
}

public sealed record ClientHelperEntry
{
    public required string RelativePath { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
}

public sealed record ServerConfigExport
{
    public int SchemaVersion { get; init; } = 1;
    public DateTimeOffset ExportedAt { get; init; } = DateTimeOffset.UtcNow;
    public bool StrictPruning { get; init; }
    public bool SyncServerModsToClients { get; init; }
    public bool? AutoSyncClientPlugin { get; init; }
    public bool? RequireProfileAuthForSync { get; init; }
    public bool? ClientLogUploadsEnabled { get; init; }
    public string? DisplayTimeZone { get; init; }
    public List<ExportedModEntry> Mods { get; init; } = [];

    public static ServerConfigExport FromManifest(ManifestDocument manifest) => new()
    {
        SchemaVersion = 1,
        ExportedAt = DateTimeOffset.UtcNow,
        StrictPruning = manifest.StrictPruning,
        SyncServerModsToClients = manifest.SyncServerModsToClients,
        AutoSyncClientPlugin = manifest.AutoSyncClientPlugin,
        RequireProfileAuthForSync = manifest.RequireProfileAuthForSync,
        ClientLogUploadsEnabled = manifest.ClientLogUploadsEnabled,
        DisplayTimeZone = manifest.DisplayTimeZone,
        Mods = manifest.Mods
            .OrderBy(kv => kv.Key.StartsWith("addon-", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(kv => kv.Value.Name, StringComparer.OrdinalIgnoreCase)
            .Select(kv =>
            {
                var m = kv.Value;
                bool isAddon = kv.Key.StartsWith("addon-", StringComparison.OrdinalIgnoreCase) ||
                               (m.ForgeUrl?.Contains("/addon/", StringComparison.OrdinalIgnoreCase) ?? false);
                return new ExportedModEntry
                {
                    ModId = kv.Key,
                    Name = m.Name,
                    Version = m.Version,
                    PinVersion = m.PinVersion,
                    Tier = m.Tier,
                    SyncToHeadless = m.SyncToHeadless,
                    ConfigPolicy = m.ConfigPolicy,
                    ForgeId = isAddon ? null : m.ForgeId,
                    ForgeUrl = m.ForgeUrl,
                    Description = m.Description,
                    IsAddon = isAddon,
                    Files = [.. m.Files]
                };
            })
            .ToList()
    };

    /// <summary>
    /// Parses either a ServerConfigExport JSON file (mods as array) or a raw manifest.json (mods as object map).
    /// </summary>
    public static ServerConfigExport Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("Config export must be a JSON object.");
        }

        if (root.TryGetProperty("mods", out var modsProp) && modsProp.ValueKind == JsonValueKind.Object)
        {
            var manifest = JsonSerializer.Deserialize<ManifestDocument>(json, ManifestDocument.JsonOptions)
                ?? throw new InvalidDataException("Failed to parse manifest.json.");
            return FromManifest(manifest);
        }

        return JsonSerializer.Deserialize<ServerConfigExport>(json, ManifestDocument.JsonOptions)
            ?? throw new InvalidDataException("Failed to parse EbiFetch config export.");
    }
}

public sealed record ExportedModEntry
{
    public required string ModId { get; init; }
    public required string Name { get; init; }
    public string Version { get; init; } = "0.0.0";
    public bool? PinVersion { get; init; }
    public string Tier { get; init; } = ModTiers.Enforced;
    public bool SyncToHeadless { get; init; }
    public string ConfigPolicy { get; init; } = ConfigPolicies.SeedIfMissing;
    public int? ForgeId { get; init; }
    public string? ForgeUrl { get; init; }
    public string Description { get; init; } = string.Empty;
    public bool IsAddon { get; init; }
    public List<ModFileEntry>? Files { get; init; }

    /// <summary>
    /// Resolves the pin value to apply during backup import: explicit true/false overrides,
    /// while a missing (null) field from an older backup preserves any existing pin.
    /// </summary>
    public bool ResolveEffectivePinVersion(bool existingPin) => PinVersion ?? existingPin;
}
