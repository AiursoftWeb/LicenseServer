using System.Globalization;
using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.MyLicensesViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Aiursoft.LicenseServer.Controllers;

[Authorize]
[LimitPerMin]
public class MyLicensesController(
    UserManager<User> userManager,
    IAuthorizationService authorizationService,
    TemplateDbContext db,
    LicenseManagementService licenseService,
    IPaddleSettingsProvider paddleSettingsProvider,
    PaddleWebhookService paddleWebhookService,
    IOptions<LicensePoolOptions> poolOptions,
    IStringLocalizer<MyLicensesController> localizer) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Devices & Licenses",
        CascadedLinksIcon = "laptop",
        CascadedLinksOrder = 2,
        LinkText = "My Devices & Licenses",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(bool buy = false, bool redeem = false, CancellationToken cancellationToken = default)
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
            .OrderBy(c => c.Status == LicenseCodeStatus.Issued ? 0 : 1)
            .ThenByDescending(c => c.BoundAtUtc)
            .ToListAsync(cancellationToken);

        var orders = await db.CommerceOrders
            .AsNoTracking()
            .Where(o => o.UserId == user.Id)
            .OrderByDescending(o => o.CreatedAtUtc)
            .Take(50)
            .ToListAsync(cancellationToken);

        var paddle = await paddleSettingsProvider.GetAsync();
        var canUseSandboxCheckout = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var checkoutEnabled = paddle.IsCheckoutConfigured && (!paddle.IsSandbox || canUseSandboxCheckout);
        var bindToken = checkoutEnabled
            ? PaddleWebhookService.ComputeUserBindToken(user.Id, paddle.WebhookSecret)
            : null;

        var model = new IndexViewModel
        {
            Licenses = licenses,
            Orders = orders,
            SupportSummary = LicenseManagementService.CalculateUnifiedSupportSummary(licenses),
            PaddleCheckoutEnabled = checkoutEnabled,
            PaddleIsSandbox = paddle.IsSandbox,
            PaddleEnvironmentName = paddle.EnvironmentName,
            PaddleClientToken = checkoutEnabled ? paddle.ClientToken : null,
            PaddleProPriceId = checkoutEnabled ? paddle.ProPriceId : null,
            PaddleLocale = checkoutEnabled ? PaddleLocaleMapper.Resolve(CultureInfo.CurrentUICulture) : null,
            CurrentUserId = checkoutEnabled ? user.Id : null,
            CurrentUserBindToken = bindToken,
            CurrentUserEmail = user.Email,
            AutoOpenCheckout = buy && checkoutEnabled,
            AutoOpenRedeem = redeem && !buy && TempData["StatusMessage"] == null && TempData["ErrorMessage"] == null,
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };
        return this.StackView(model);
    }

    [HttpGet]
    public async Task<IActionResult> OrderStatus(string? transactionId, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return BadRequest(new { found = false });
        }

        var trimmed = transactionId.Trim();
        var paddle = await paddleSettingsProvider.GetAsync();
        var order = await db.CommerceOrders
            .AsNoTracking()
            .FirstOrDefaultAsync(
                o => o.UserId == user.Id && o.ProviderTransactionId == trimmed,
                cancellationToken);

        if (order == null &&
            paddle.IsApiConfigured &&
            PaddleWebhookService.IsValidPaddleTransactionId(trimmed))
        {
            var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var synced = await paddleWebhookService.TrySyncTransactionFromApiAsync(
                trimmed,
                paddle,
                remoteIp,
                CancellationToken.None);
            if (synced)
            {
                order = await db.CommerceOrders
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        o => o.UserId == user.Id && o.ProviderTransactionId == trimmed,
                        cancellationToken);
            }
        }

        if (order == null)
        {
            return Json(new
            {
                found = false,
                fulfilled = false,
                status = "Pending",
                licenseCount = 0
            });
        }

        // FINANCIAL INVARIANT (MR !77): Count only active Issued codes so revoked/replaced or refunded
        // keys attached to the same CommerceOrder are never reported as extra active licenses.
        var licenseCount = await db.LicenseCodes
            .CountAsync(c => c.CommerceOrderId == order.Id && c.Status == LicenseCodeStatus.Issued, cancellationToken);

        return Json(new
        {
            found = true,
            fulfilled = order.Status == CommerceOrderStatus.Fulfilled,
            status = order.Status.ToString(),
            licenseCount,
            customerEmail = order.CustomerEmail,
            emailSent = order.DeliveryEmailSentAtUtc.HasValue
        });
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
        var message = result.Status switch
        {
            LicenseRedeemStatus.Redeemed => localizer["Activation code linked to your account. Your devices and official support are now synced."].Value,
            LicenseRedeemStatus.AlreadyBoundToCurrentUser => localizer["This activation code is already linked to your account."].Value,
            LicenseRedeemStatus.InvalidFormat => localizer["Please enter a valid 20-character activation code (for example, XXXXX-XXXXX-XXXXX-XXXXX)."].Value,
            LicenseRedeemStatus.PreviewCodeNotRedeemable => localizer["Preview codes can only be entered directly during AnduinOS setup or in About AnduinOS, and cannot be linked to an account."].Value,
            LicenseRedeemStatus.NotFound => localizer["We couldn't find that activation code. Please check for typos and try again."].Value,
            LicenseRedeemStatus.NotIssued => localizer["This activation code has not been activated for sale yet. Please double-check your code or contact support."].Value,
            LicenseRedeemStatus.Refunded => localizer["This activation code has been refunded and can no longer be linked."].Value,
            LicenseRedeemStatus.Revoked => localizer["This activation code is no longer valid."].Value,
            LicenseRedeemStatus.AlreadyBoundToAnotherAccount => localizer["This activation code is already linked to another account."].Value,
            _ => localizer["We couldn't link that activation code. Please try again."].Value
        };

        if (result.Success)
        {
            TempData["StatusMessage"] = message;
        }
        else
        {
            TempData["ErrorMessage"] = message;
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
            ? localizer["Device removed. One slot is now available for another computer."].Value
            : localizer["We couldn't remove that device. It may have already been removed."].Value;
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
            ? localizer["Device name updated."].Value
            : localizer["We couldn't update the device name. Please try again."].Value;
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> Certificate(int id, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var license = await db.LicenseCodes
            .AsNoTracking()
            .Include(c => c.CommerceOrder)
            .FirstOrDefaultAsync(
                c => c.Id == id && c.OwnerUserId == user.Id,
                cancellationToken);

        if (license == null || license.Status != LicenseCodeStatus.Issued)
        {
            return NotFound();
        }

        var holderName = !string.IsNullOrWhiteSpace(user.DisplayName)
            ? user.DisplayName
            : user.Email;
        var isSandbox = license.CommerceOrder?.Environment == CommerceEnvironment.Sandbox;

        var model = CertificateViewModel.FromLicense(
            license: license,
            poolOptions: poolOptions.Value,
            holderName: holderName,
            isSandboxOrder: isSandbox,
            backUrl: Url.Action(nameof(Index), "MyLicenses") ?? "/MyLicenses",
            backLabel: "Back to My Licenses");

        return View("~/Views/Shared/LicenseCertificate.cshtml", model);
    }
}
