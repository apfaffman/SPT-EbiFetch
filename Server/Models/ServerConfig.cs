namespace EbiFetch.Server.Models;

public sealed record ServerConfig
{
    public string UploadToken { get; init; } = string.Empty;
    public int MaxLogUploadMb { get; init; } = 50;
    public int MaxRetainedLogsPerProfile { get; init; } = 5;
    public string ForgeApiBaseUrl { get; init; } = "https://sp-mod.com/api/v0";
    public string ForgeSiteUrl { get; init; } = "https://sp-mod.com";
    public string SevenZipPath { get; init; } = string.Empty;
}
