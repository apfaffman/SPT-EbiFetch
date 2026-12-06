using System.Text.Json;
using EbiFetch.Server.Models;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;

namespace EbiFetch.Server.Services;

[Injectable(InjectionType.Singleton)]
public sealed class ServerConfigService
{
    public ServerConfig Current { get; }

    public ServerConfigService(ServerPathService paths, ILogger<ServerConfigService> logger)
        : this(LoadFromDisk(Path.Combine(paths.ModFolder, "config.json"), logger))
    {
    }

    internal ServerConfigService(ServerConfig config)
    {
        Current = config;
    }

    private static ServerConfig LoadFromDisk(string configPath, ILogger logger)
    {
        if (!File.Exists(configPath))
        {
            return new ServerConfig();
        }

        try
        {
            string json = File.ReadAllText(configPath);
            return JsonSerializer.Deserialize<ServerConfig>(json, ManifestDocument.JsonOptions) ?? new ServerConfig();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "EbiFetch: failed to parse {Path}; using defaults.", configPath);
            return new ServerConfig();
        }
    }
}
