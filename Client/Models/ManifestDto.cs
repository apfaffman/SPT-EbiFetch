using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PFAFFO.EbiFetch.Models;

public sealed class ManifestDto
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("updatedAt")]
    public string? UpdatedAt { get; set; }

    [JsonPropertyName("strictPruning")]
    public bool StrictPruning { get; set; }

    [JsonPropertyName("syncServerModsToClients")]
    public bool SyncServerModsToClients { get; set; }

    [JsonPropertyName("clientHelpers")]
    public List<ClientHelperDto>? ClientHelpers { get; set; }

    [JsonPropertyName("mods")]
    public Dictionary<string, ManifestModDto> Mods { get; set; } = new Dictionary<string, ManifestModDto>();
}

public sealed class ClientHelperDto
{
    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }
}

public sealed class ManifestModDto
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("tier")]
    public string Tier { get; set; } = "enforced";

    [JsonPropertyName("syncToHeadless")]
    public bool SyncToHeadless { get; set; }

    [JsonPropertyName("version")]
    public string Version { get; set; } = string.Empty;

    [JsonPropertyName("forgeId")]
    public int? ForgeId { get; set; }

    [JsonPropertyName("forgeUrl")]
    public string? ForgeUrl { get; set; }

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    [JsonPropertyName("configPolicy")]
    public string ConfigPolicy { get; set; } = "seed_if_missing";

    [JsonPropertyName("files")]
    public List<ManifestFileDto> Files { get; set; } = new List<ManifestFileDto>();
}

public sealed class ManifestFileDto
{
    [JsonPropertyName("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("side")]
    public string Side { get; set; } = string.Empty;
}
