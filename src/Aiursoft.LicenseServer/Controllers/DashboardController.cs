using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Models.DashboardViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.LicenseServer.Controllers;

[LimitPerMin]
public class DashboardController(
    LicensePoolService poolService,
    LicenseHashIndexService hashIndex,
    IAuthorizationService authorizationService) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Home",
        CascadedLinksIcon = "home",
        CascadedLinksOrder = 1,
        LinkText = "Dashboard",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var state = await poolService.GetPoolStateAsync(cancellationToken);
        var canReadAll = User.Identity?.IsAuthenticated == true &&
                         (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReadAllLicenses)).Succeeded;

        var model = new IndexViewModel
        {
            PoolInitiated = state is { Initiated: true },
            ProductEdition = state?.ProductEdition ?? "anduinos-pro-2",
            TotalCodes = state?.TotalCodes ?? 0,
            SigningKeyId = state?.SigningKeyId ?? string.Empty,
            ArchiveSha256 = state?.ArchiveSha256 ?? string.Empty,
            HashIndexLoaded = hashIndex.IsLoaded,
            HashIndexCount = hashIndex.Count,
            HashIndexMemoryBytes = hashIndex.MemoryBytes,
            CanReadAllLicenses = canReadAll
        };
        return this.StackView(model);
    }
}
