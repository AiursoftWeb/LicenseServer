using Aiursoft.LicenseServer.Configuration;
using Microsoft.Extensions.Options;

namespace Aiursoft.LicenseServer.Services.Licensing;

public class LicensePoolStartupService(
    LicensePoolService poolService,
    IOptions<LicensePoolOptions> options,
    ILogger<LicensePoolStartupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.AutoInitializeOnStartup)
        {
            return;
        }

        try
        {
            await poolService.EnsurePoolInitializedAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            logger.LogInformation("License pool startup initialization was canceled.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "License pool startup initialization failed.");
        }
    }
}
