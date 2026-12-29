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

public sealed class InspectLocalHintsRequest
{
    public LocalOrderHintInput[]? Hints { get; set; }
}

public sealed class SendClaimOtpRequest
{
    public int OrderId { get; set; }

    public string? ClaimToken { get; set; }

    public string? UiLocale { get; set; }
}

public sealed class VerifyClaimOtpRequest
{
    public int OrderId { get; set; }

    public string? OtpCode { get; set; }
}

public sealed class DismissOrderClaimRequest
{
    public int OrderId { get; set; }
}

[Authorize]
[LimitPerMin]
public class MyLicensesController(
    UserManager<User> userManager,
    IAuthorizationService authorizationService,
    TemplateDbContext db,
    LicenseManagementService licenseService,
    IPaddleSettingsProvider paddleSettingsProvider,
    PaddleWebhookService paddleWebhookService,
    GuestOrderClaimService guestOrderClaimService,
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
    public async Task<IActionResult> Index(
        bool buy = false,
        bool redeem = false,
        string? emailClaim = null,
        CancellationToken cancellationToken = default)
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

        var statusMessage = TempData["StatusMessage"] as string;
        var errorMessage = TempData["ErrorMessage"] as string;

        // Strictly read-only on GET: never bind on GET to prevent email link-scanner / CSRF consumption.
        PendingEmailClaimInfo? pendingEmailClaim = null;
        if (!string.IsNullOrWhiteSpace(emailClaim))
        {
            var inspectResult = await guestOrderClaimService.InspectEmailClaimLinkAsync(
                user, emailClaim, canUseSandboxCheckout, cancellationToken);
            if (inspectResult.Status == EmailClaimInspectStatus.Valid)
            {
                pendingEmailClaim = inspectResult.Claim;
            }
            else if (inspectResult.Status == EmailClaimInspectStatus.AlreadyBoundToCurrentUser)
            {
                statusMessage ??= localizer["This order is already linked to your account."].Value;
            }
            else
            {
                errorMessage ??= localizer["This order link is invalid, expired, or has already been used. You can still link your 20-character activation code or contact billing support."].Value;
            }
        }

        var emailMatchedClaims = await guestOrderClaimService.FindEmailMatchedUnclaimedOrdersAsync(
            user, canUseSandboxCheckout, cancellationToken);
        var autoOpenCheckout = buy && checkoutEnabled;
        var autoOpenRedeem = redeem && !buy && pendingEmailClaim == null && statusMessage == null && errorMessage == null;
        var autoOpenClaimModal = emailMatchedClaims.Count > 0 &&
                                 licenses.Count == 0 &&
                                 pendingEmailClaim == null &&
                                 !autoOpenCheckout &&
                                 !autoOpenRedeem &&
                                 string.IsNullOrWhiteSpace(statusMessage) &&
                                 string.IsNullOrWhiteSpace(errorMessage);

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
            AutoOpenCheckout = autoOpenCheckout,
            AutoOpenRedeem = autoOpenRedeem,
            EmailMatchedClaims = emailMatchedClaims,
            PendingEmailClaim = pendingEmailClaim,
            AutoOpenClaimModal = autoOpenClaimModal,
            StatusMessage = statusMessage,
            ErrorMessage = errorMessage
        };
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> InspectLocalHints(
        [FromBody] InspectLocalHintsRequest? request,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Unauthorized();
        }

        var includeSandbox = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var result = await guestOrderClaimService.InspectLocalHintsAsync(
            user, request?.Hints, includeSandbox, cancellationToken);

        return Json(new
        {
            hints = result.Hints.Select(h => new
            {
                orderId = h.OrderId,
                transactionId = h.TransactionId,
                productName = DevicePresentationHelper.GetEditionDisplayName(h.ProductEdition),
                quantity = h.Quantity,
                orderDate = h.CreatedAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                maskedEmail = h.MaskedEmail,
                hasCheckoutEmail = h.HasCheckoutEmail,
                isSandbox = h.IsSandbox,
                activeDeviceCount = h.ActiveDeviceCount,
                alreadyMatchedByUserEmail = h.AlreadyMatchedByUserEmail
            }),
            staleTransactionIds = result.StaleTransactionIds
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SendClaimOtp(
        [FromBody] SendClaimOtpRequest? request,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Unauthorized();
        }

        if (request == null || request.OrderId <= 0)
        {
            return BadRequest(new { success = false, message = localizer["We couldn't find that unlinked order."].Value });
        }

        var includeSandbox = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var effectiveLocale = !string.IsNullOrWhiteSpace(request.UiLocale)
            ? request.UiLocale
            : CultureInfo.CurrentUICulture.Name;
        var result = await guestOrderClaimService.SendClaimOtpAsync(
            user: user,
            orderId: request.OrderId,
            claimToken: request.ClaimToken,
            uiLocale: effectiveLocale,
            includeSandbox: includeSandbox,
            cancellationToken: cancellationToken);

        var message = result.Status switch
        {
            ClaimOperationStatus.OtpSent => localizer["A 6-digit verification code has been sent to {0}. Enter it below to link this order.", result.MaskedEmail ?? string.Empty].Value,
            ClaimOperationStatus.CooldownActive => localizer["Please wait {0} seconds before requesting another verification code.", result.RetryAfterSeconds ?? 60].Value,
            ClaimOperationStatus.RateLimitExceeded => localizer["Too many verification code requests. Please try again later or enter your 20-character activation code."].Value,
            ClaimOperationStatus.NoEmailAvailable => localizer["No email address is recorded on this order. Please enter your 20-character activation code or contact billing support."].Value,
            ClaimOperationStatus.EmailDeliveryFailed => localizer["We couldn't send the verification email right now. Please try again shortly, enter your 20-character activation code, or contact billing support."].Value,
            _ => localizer["We couldn't find that unlinked order."].Value
        };

        return Json(new
        {
            success = result.Success,
            status = result.Status.ToString(),
            maskedEmail = result.MaskedEmail,
            retryAfterSeconds = result.RetryAfterSeconds,
            message
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> VerifyClaimOtp(
        [FromBody] VerifyClaimOtpRequest? request,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Unauthorized();
        }

        if (request == null || request.OrderId <= 0)
        {
            return BadRequest(new { success = false, message = localizer["We couldn't find that unlinked order."].Value });
        }

        var includeSandbox = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await guestOrderClaimService.VerifyClaimOtpAndBindAsync(
            user: user,
            orderId: request.OrderId,
            rawOtpCode: request.OtpCode,
            ipAddress: ip,
            includeSandbox: includeSandbox,
            cancellationToken: cancellationToken);

        var message = result.Status switch
        {
            ClaimOperationStatus.Bound => localizer["Order linked to your account. Your licenses, activated computers, and official support are now synced."].Value,
            ClaimOperationStatus.AlreadyBoundToCurrentUser => localizer["This order is already linked to your account."].Value,
            ClaimOperationStatus.AlreadyBoundToAnotherAccount => localizer["This order is already linked to another account."].Value,
            ClaimOperationStatus.InvalidOtpFormat => localizer["Please enter the 6-digit verification code from your email."].Value,
            ClaimOperationStatus.NoActiveChallenge => localizer["Please request a verification code first."].Value,
            ClaimOperationStatus.OtpExpired => localizer["This verification code has expired. Please request a new code."].Value,
            ClaimOperationStatus.OtpLocked => localizer["Too many incorrect attempts. Please request a new verification code."].Value,
            ClaimOperationStatus.InvalidOtp => localizer["Incorrect verification code. You have {0} attempts remaining.", result.AttemptsRemaining ?? 0].Value,
            _ => localizer["We couldn't find that unlinked order."].Value
        };

        if (result.Success)
        {
            TempData["StatusMessage"] = message;
        }

        return Json(new
        {
            success = result.Success,
            status = result.Status.ToString(),
            attemptsRemaining = result.AttemptsRemaining,
            message
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DismissOrderClaim(
        [FromBody] DismissOrderClaimRequest? request,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Unauthorized();
        }

        if (request == null || request.OrderId <= 0)
        {
            return BadRequest(new { success = false });
        }

        var includeSandbox = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var result = await guestOrderClaimService.DismissOrderClaimAsync(user, request.OrderId, includeSandbox, cancellationToken);
        return Json(new { success = result.Success });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ClaimByEmailToken(
        int orderId,
        string? token,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var includeSandbox = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await guestOrderClaimService.ClaimByEmailTokenAsync(
            user: user,
            orderId: orderId,
            rawToken: token,
            ipAddress: ip,
            includeSandbox: includeSandbox,
            cancellationToken: cancellationToken);

        if (result.Success)
        {
            TempData["StatusMessage"] = result.Status == ClaimOperationStatus.AlreadyBoundToCurrentUser
                ? localizer["This order is already linked to your account."].Value
                : localizer["Order linked to your account. Your licenses, activated computers, and official support are now synced."].Value;
        }
        else
        {
            TempData["ErrorMessage"] = result.Status == ClaimOperationStatus.AlreadyBoundToAnotherAccount
                ? localizer["This order is already linked to another account."].Value
                : localizer["This order link is invalid, expired, or has already been used. You can still link your 20-character activation code or contact billing support."].Value;
        }

        return RedirectToAction(nameof(Index));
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
