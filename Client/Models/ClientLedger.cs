using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PFAFFO.EbiFetch.Models;

/// <summary>
/// Tracks files managed by EbiFetch (BepInEx/config/.ebifetch-ledger.json) so cleanup
/// removes only EbiFetch-installed files and never touches unmanaged user mods.
/// </summary>
public sealed class ClientLedger
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; } = 2;

    [JsonPropertyName("installedHashes")]
    public Dictionary<string, string> InstalledHashes { get; set; } = new();

    [JsonPropertyName("originalHashes")]
    public Dictionary<string, string> OriginalHashes { get; set; } = new();

    [JsonPropertyName("managedFiles")]
    public List<string> ManagedFiles { get; set; } = new List<string>();
}
