using System.Collections.Generic;
using Newtonsoft.Json;

namespace PFAFFO.EbiFetch.Models;

public sealed class ManifestDto
{
    [JsonProperty("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonProperty("updatedAt")]
    public string? UpdatedAt { get; set; }

    [JsonProperty("strictPruning")]
    public bool StrictPruning { get; set; }

    [JsonProperty("syncServerModsToClients")]
    public bool SyncServerModsToClients { get; set; }

    [JsonProperty("clientHelpers")]
    public List<ClientHelperDto>? ClientHelpers { get; set; }

    [JsonProperty("mods")]
    public Dictionary<string, ManifestModDto> Mods { get; set; } = new Dictionary<string, ManifestModDto>();
}

public sealed class ClientHelperDto
{
    [JsonProperty("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonProperty("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonProperty("size")]
    public long Size { get; set; }
}

public sealed class ManifestModDto
{
    [JsonProperty("name")]
    public string Name { get; set; } = string.Empty;

    [JsonProperty("tier")]
    public string Tier { get; set; } = "enforced";

    [JsonProperty("syncToHeadless")]
    public bool SyncToHeadless { get; set; }

    [JsonProperty("version")]
    public string Version { get; set; } = string.Empty;

    [JsonProperty("forgeId")]
    public int? ForgeId { get; set; }

    [JsonProperty("forgeUrl")]
    public string? ForgeUrl { get; set; }

    [JsonProperty("description")]
    public string Description { get; set; } = string.Empty;

    [JsonProperty("configPolicy")]
    public string ConfigPolicy { get; set; } = "seed_if_missing";

    [JsonProperty("files")]
    public List<ManifestFileDto> Files { get; set; } = new List<ManifestFileDto>();
}

public sealed class ManifestFileDto
{
    [JsonProperty("relativePath")]
    public string RelativePath { get; set; } = string.Empty;

    [JsonProperty("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonProperty("size")]
    public long Size { get; set; }

    [JsonProperty("side")]
    public string Side { get; set; } = string.Empty;
}
