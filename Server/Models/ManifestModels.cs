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
    public int? ForgeId { get; init; }
    public string? ForgeUrl { get; init; }
    public string Description { get; init; } = string.Empty;
    public string ConfigPolicy { get; init; } = ConfigPolicies.SeedIfMissing;
    public List<ModFileEntry> Files { get; init; } = [];
}

public sealed record ModFileEntry
{
    public required string RelativePath { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public required string Side { get; init; }
}
