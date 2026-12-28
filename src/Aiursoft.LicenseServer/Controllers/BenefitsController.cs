using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.BenefitsViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Controllers;

[AllowAnonymous]
[LimitPerMin]
public class BenefitsController(
    UserManager<User> userManager,
    TemplateDbContext db,
    IAuthorizationService authorizationService,
    IPaddleSettingsProvider paddleSettingsProvider) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Pro Benefits",
        CascadedLinksIcon = "sparkles",
        CascadedLinksOrder = 4,
        LinkText = "My Pro Benefits",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var isSignedIn = User.Identity?.IsAuthenticated == true;
        var paddle = await paddleSettingsProvider.GetAsync();
        var canUseSandboxCheckout = isSignedIn &&
                                    (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var checkoutEnabled = paddle.IsCheckoutConfigured && (!paddle.IsSandbox || canUseSandboxCheckout);

        var model = new IndexViewModel
        {
            IsSignedIn = isSignedIn,
            PaddleCheckoutEnabled = checkoutEnabled
        };

        if (isSignedIn)
        {
            var user = await userManager.GetUserAsync(User);
            if (user != null)
            {
                model.UserDisplayName = string.IsNullOrWhiteSpace(user.DisplayName)
                    ? user.UserName ?? string.Empty
                    : user.DisplayName;

                var licenses = await db.LicenseCodes
                    .AsNoTracking()
                    .Include(c => c.Activations)
                    .Where(c => c.OwnerUserId == user.Id)
                    .OrderBy(c => c.Status == LicenseCodeStatus.Issued ? 0 : 1)
                    .ThenByDescending(c => c.BoundAtUtc)
                    .ToListAsync(cancellationToken);

                var activeLicenses = licenses.Where(l => l.Status == LicenseCodeStatus.Issued).ToList();
                var activeDevicesCount = activeLicenses.Sum(l => l.Activations.Count(a => a.IsActive));

                model.HasActiveProLicense = activeLicenses.Count > 0;
                model.ActiveLicensesCount = activeLicenses.Count;
                model.TotalActiveDevices = activeDevicesCount;
                model.TotalDeviceSlots = activeLicenses.Sum(l => l.MaxActiveDevices);
                model.FirstActiveLicenseId = activeLicenses.FirstOrDefault()?.Id;
                model.SupportSummary = LicenseManagementService.CalculateUnifiedSupportSummary(licenses);
            }
        }

        return this.StackView(model);
    }
}
