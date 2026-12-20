using Microsoft.Extensions.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Utils;

namespace EbiFetch.Server;

[Injectable(TypePriority = OnLoadOrder.Preload + 2)]
public sealed class EbiFetchServer(
    ILogger<EbiFetchServer> logger,
    Services.ManifestStore manifestStore,
    Services.ModInstallerService installer,
    Services.ActivityLogService activityLog,
    Services.ClientStatusService clientStatus,
    Services.SptReleaseService sptRelease) : IOnLoad
{
    public async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        installer.SweepStartupDebris();
        await manifestStore.LoadAsync(cancellationToken);
        await clientStatus.LoadAsync(cancellationToken);
        activityLog.Load();
        string sptVersion = ProgramStatics.SPT_VERSION().ToString();
        sptRelease.WarmInBackground(sptVersion);
        logger.LogInformation("EbiFetch server mod loaded (SPT {SptVersion}). Admin UI available at /ebifetch", sptVersion);
    }
}
