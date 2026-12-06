using System.Collections.Generic;
using Newtonsoft.Json;

namespace PFAFFO.EbiFetch.Models;

/// <summary>
/// Tracks files managed by EbiFetch (BepInEx/config/.ebifetch-ledger.json) so cleanup
/// removes only EbiFetch-installed files and never touches unmanaged user mods.
/// </summary>
public sealed class ClientLedger
{
    [JsonProperty("schemaVersion")]
    public int SchemaVersion { get; set; } = 1;

    [JsonProperty("managedFiles")]
    public List<string> ManagedFiles { get; set; } = new List<string>();
}
