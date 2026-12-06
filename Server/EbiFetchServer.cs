using System.Text.Json;
using EbiFetch.Server.Models;
using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;

namespace EbiFetch.Server;

[Injectable(TypePriority = OnLoadOrder.Preload + 2)]
public sealed class EbiFetchServer(
    ILogger<EbiFetchServer> logger,
    Services.ServerPathService paths,
    Services.ManifestStore manifestStore,
    Services.ModInstallerService installer) : IOnLoad
{
    public ServerConfig Config { get; private set; } = new();

    public async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        Config = LoadConfig();
        installer.SweepStartupDebris();
        await manifestStore.LoadAsync(cancellationToken);
        logger.LogInformation("EbiFetch server mod loaded (SPT 4.1.6). Admin UI available at /ebifetch");
    }

    private ServerConfig LoadConfig()
    {
        string configPath = Path.Combine(paths.ModFolder, "config.json");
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
            logger.LogWarning(ex, "EbiFetch: failed to parse {Path}; using default config.", configPath);
            return new ServerConfig();
        }
    }
}
