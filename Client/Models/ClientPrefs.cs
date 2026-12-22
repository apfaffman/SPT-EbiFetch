using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace PFAFFO.EbiFetch.Models;

/// <summary>
/// Shared preference file (BepInEx/config/ebifetch-prefs.json) read and written identically
/// by both EbiFetch.dll and ebifetch-ui.
/// </summary>
public sealed class ClientPrefs
{
    [JsonPropertyName("serverUrl")]
    public string ServerUrl { get; set; } = string.Empty;

    [JsonPropertyName("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonPropertyName("uploadLogs")]
    public bool UploadLogs { get; set; }

    [JsonPropertyName("uploadToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string UploadToken { get; set; } = string.Empty;

    [JsonPropertyName("enabledOptionalMods")]
    public List<string> EnabledOptionalMods { get; set; } = new List<string>();
}
