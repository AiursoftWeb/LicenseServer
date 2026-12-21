using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.DashboardViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Controllers;

[LimitPerMin]
public class DashboardController(
    UserManager<User> userManager,
    TemplateDbContext db,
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
        var isSignedIn = User.Identity?.IsAuthenticated == true;
        var canReadAll = isSignedIn &&
                         (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReadAllLicenses)).Succeeded;

        var model = new IndexViewModel
        {
            IsSignedIn = isSignedIn,
            CanReadAllLicenses = canReadAll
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
                    .Include(c => c.Activations.OrderByDescending(a => a.IsActive).ThenByDescending(a => a.LastActivatedAtUtc))
                    .Where(c => c.OwnerUserId == user.Id)
                    .OrderByDescending(c => c.BoundAtUtc)
                    .ToListAsync(cancellationToken);

                var activeLicenses = licenses.Where(l => l.Status == LicenseCodeStatus.Issued).ToList();
                var activeDevices = activeLicenses
                    .SelectMany(l => l.Activations.Where(a => a.IsActive))
                    .OrderByDescending(a => a.LastActivatedAtUtc)
                    .ToList();

                model.Licenses = licenses;
                model.ActiveDevices = activeDevices;
                model.TotalActiveDevices = activeDevices.Count;
                model.TotalDeviceSlots = activeLicenses.Sum(l => l.MaxActiveDevices);
                model.SupportSummary = LicenseManagementService.CalculateUnifiedSupportSummary(licenses);
            }
        }

        return this.StackView(model);
    }
}
