using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.MyLicensesViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Controllers;

[Authorize]
[LimitPerMin]
public class MyLicensesController(
    UserManager<User> userManager,
    TemplateDbContext db,
    LicenseManagementService licenseService) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Devices & Licenses",
        CascadedLinksIcon = "laptop",
        CascadedLinksOrder = 2,
        LinkText = "My Devices & Licenses",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var licenses = await db.LicenseCodes
            .AsNoTracking()
            .Include(c => c.Activations.OrderByDescending(a => a.IsActive).ThenByDescending(a => a.LastActivatedAtUtc))
            .Where(c => c.OwnerUserId == user.Id)
            .OrderByDescending(c => c.BoundAtUtc)
            .ToListAsync(cancellationToken);

        var model = new IndexViewModel
        {
            Licenses = licenses,
            SupportSummary = LicenseManagementService.CalculateUnifiedSupportSummary(licenses),
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Redeem(string? redeemCodeInput, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await licenseService.RedeemCodeAsync(redeemCodeInput, user.Id, ip, cancellationToken);
        if (result.Success)
        {
            TempData["StatusMessage"] = result.Message;
        }
        else
        {
            TempData["ErrorMessage"] = result.Message;
        }

        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveDevice(int licenseId, int activationId, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var ok = await licenseService.RemoveDeviceAsync(
            licenseId, activationId, user.Id, allowAnyOwner: false, ip, cancellationToken);
        TempData[ok ? "StatusMessage" : "ErrorMessage"] = ok
            ? "Device removed. The slot is now available for another computer."
            : "Could not remove the specified device.";
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RenameDevice(
        int licenseId,
        int activationId,
        string? nickname,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ok = await licenseService.RenameDeviceAsync(
            licenseId, activationId, nickname, user.Id, allowAnyOwner: false, cancellationToken);
        TempData[ok ? "StatusMessage" : "ErrorMessage"] = ok
            ? "Device name updated."
            : "Could not update device name.";
        return RedirectToAction(nameof(Index));
    }
}
