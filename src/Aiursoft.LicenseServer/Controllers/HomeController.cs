using Aiursoft.LicenseServer.Models.HomeViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.LicenseServer.Controllers;

[LimitPerMin]
public class HomeController(
    LicensePoolService poolService,
    LicenseHashIndexService hashIndex) : Controller
{
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var state = await poolService.GetPoolStateAsync(cancellationToken);
        var model = new IndexViewModel
        {
            PoolInitiated = state is { Initiated: true },
            ProductEdition = state?.ProductEdition ?? "anduinos-pro-2",
            TotalCodes = state?.TotalCodes ?? 0,
            SigningKeyId = state?.SigningKeyId ?? string.Empty,
            SigningPublicKeyBase64 = state?.SigningPublicKeyBase64 ?? string.Empty,
            ArchiveSha256 = state?.ArchiveSha256 ?? string.Empty,
            HashIndexLoaded = hashIndex.IsLoaded,
            HashIndexMemoryBytes = hashIndex.MemoryBytes
        };
        return this.SimpleView(model);
    }
}
