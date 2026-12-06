using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;

namespace EbiFetch.Server;

[Injectable(TypePriority = OnLoadOrder.Preload + 2)]
public sealed class EbiFetchServer(
    ILogger<EbiFetchServer> logger,
    Services.ManifestStore manifestStore,
    Services.ModInstallerService installer) : IOnLoad
{
    public async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        installer.SweepStartupDebris();
        await manifestStore.LoadAsync(cancellationToken);
        logger.LogInformation("EbiFetch server mod loaded (SPT 4.1.6). Admin UI available at /ebifetch");
    }
}
