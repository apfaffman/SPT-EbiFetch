using System.Runtime.CompilerServices;
using System.Runtime.Loader;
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
    private static int _resolverRegistered;

#pragma warning disable CA2255 // Intentional: register private ebi-lib/SharpCompress.dll resolver before mod services load.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void RegisterPrivateDependencyResolver()
    {
        if (Interlocked.Exchange(ref _resolverRegistered, 1) != 0)
        {
            return;
        }

        var asm = typeof(EbiFetchServer).Assembly;
        var alc = AssemblyLoadContext.GetLoadContext(asm) ?? AssemblyLoadContext.Default;
        alc.Resolving += (context, name) =>
        {
            string? candidate = ResolvePrivateDependencyPath(asm.Location, name.Name);
            return candidate is not null ? context.LoadFromAssemblyPath(candidate) : null;
        };
    }

    internal static string? ResolvePrivateDependencyPath(string? assemblyLocation, string? assemblyName)
    {
        if (!string.Equals(assemblyName, "SharpCompress", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(assemblyLocation))
        {
            return null;
        }

        string? dir = Path.GetDirectoryName(assemblyLocation);
        if (string.IsNullOrEmpty(dir))
        {
            return null;
        }

        string libPath = Path.Combine(dir, "ebi-lib", "SharpCompress.dll");
        return File.Exists(libPath) ? libPath : null;
    }

    public async Task OnLoadAsync(CancellationToken cancellationToken)
    {
        installer.SweepStartupDebris();
        await manifestStore.LoadAsync(cancellationToken);
        await clientStatus.LoadAsync(cancellationToken);
        activityLog.Load();
        await installer.CleanupLegacyTopLevelSharpCompressOnStartupAsync(cancellationToken);
        string sptVersion = ProgramStatics.SPT_VERSION().ToString();
        sptRelease.WarmInBackground(sptVersion);
        logger.LogInformation("EbiFetch server mod loaded (SPT {SptVersion}). Admin UI available at /ebifetch", sptVersion);
    }
}
