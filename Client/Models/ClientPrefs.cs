using System.Collections.Generic;
using Newtonsoft.Json;

namespace PFAFFO.EbiFetch.Models;

/// <summary>
/// Shared preference file (BepInEx/config/ebifetch-prefs.json) read and written identically
/// by both EbiFetch.dll and ebifetch-ui.
/// </summary>
public sealed class ClientPrefs
{
    [JsonProperty("serverUrl")]
    public string ServerUrl { get; set; } = string.Empty;

    [JsonProperty("profileId")]
    public string ProfileId { get; set; } = string.Empty;

    [JsonProperty("uploadLogs")]
    public bool UploadLogs { get; set; }

    [JsonProperty("uploadToken", DefaultValueHandling = DefaultValueHandling.Ignore)]
    public string UploadToken { get; set; } = string.Empty;

    public bool ShouldSerializeUploadToken() => !string.IsNullOrEmpty(UploadToken);

    [JsonProperty("enabledOptionalMods")]
    public List<string> EnabledOptionalMods { get; set; } = new List<string>();
}
