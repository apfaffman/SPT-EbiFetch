using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Web;

namespace EbiFetch.Server;

public sealed record ModMetadata : IModMetadata, IModBlazorMetadata
{
    public string ModGuid { get; init; } = "com.pfaffo.ebifetch";
    public string Name { get; init; } = "EbiFetch";
    public string Author { get; init; } = "PFAFFO";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("2.0.0-rc1");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~5.0.0");
    public bool HasPrepatcher { get; init; } = false;
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; } = "https://github.com/apfaffman/SPT-EbiFetch";
    public string License { get; init; } = "MIT";

    // IModBlazorMetadata — registers EbiFetch on SPT's :6969 SIC landing page
    public string? WWWRootUrl { get; init; } = "EbiFetch";
    public string? HomePage { get; init; } = "/ebifetch";
    public string? HomePageDescription { get; init; } = "SPT Mod manager and client sync";
}
