using System.Globalization;
using System.Security.Cryptography;
using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.BuyViewModels;
using CertificateViewModel = Aiursoft.LicenseServer.Models.MyLicensesViewModels.CertificateViewModel;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace Aiursoft.LicenseServer.Controllers;

public sealed class GuestOrderStatusRequest
{
    public string? TransactionId { get; set; }

    public string? ClaimToken { get; set; }
}

public sealed class GuestCertificateRequest
{
    public string? TransactionId { get; set; }

    public string? ClaimToken { get; set; }

    public int LicenseId { get; set; }
}

[AllowAnonymous]
[LimitPerMin]
public class BuyController(
    UserManager<User> userManager,
    IAuthorizationService authorizationService,
    TemplateDbContext db,
    IPaddleSettingsProvider paddleSettingsProvider,
    PaddleWebhookService paddleWebhookService,
    IOptions<LicensePoolOptions> poolOptions) : Controller
{
    [HttpGet]
    [HttpHead]
    public async Task<IActionResult> Index(bool autoOpen = false)
    {
        Response.Headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.AcceptLanguage);
        var paddle = await paddleSettingsProvider.GetAsync();
        User? currentUser = null;
        if (User.Identity?.IsAuthenticated == true)
        {
            currentUser = await userManager.GetUserAsync(User);
        }

        var canUseSandboxCheckout = currentUser != null &&
                                    (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var sandboxRestricted = paddle.IsCheckoutConfigured && paddle.IsSandbox && !canUseSandboxCheckout;
        var checkoutEnabled = paddle.IsCheckoutConfigured && !sandboxRestricted;
        var bindToken = checkoutEnabled && currentUser != null
            ? PaddleWebhookService.ComputeUserBindToken(currentUser.Id, paddle.WebhookSecret)
            : null;

        var model = new IndexViewModel
        {
            IsSignedIn = currentUser != null,
            PaddleCheckoutEnabled = checkoutEnabled,
            PaddleIsSandbox = paddle.IsSandbox,
            SandboxRestrictedForPublic = sandboxRestricted,
            PaddleEnvironmentName = paddle.EnvironmentName,
            PaddleClientToken = checkoutEnabled ? paddle.ClientToken : null,
            PaddleProPriceId = checkoutEnabled ? paddle.ProPriceId : null,
            PaddleLocale = checkoutEnabled ? PaddleLocaleMapper.Resolve(CultureInfo.CurrentUICulture) : null,
            ShowMobileWeChatPayHint = checkoutEnabled &&
                                      ShouldShowMobileWeChatPayHint(
                                          CultureInfo.CurrentUICulture,
                                          Request.Headers.UserAgent.ToString()),
            CurrentUserId = checkoutEnabled ? currentUser?.Id : null,
            CurrentUserBindToken = bindToken,
            CurrentUserEmail = currentUser?.Email,
            InitialClaimToken = RandomNumberGenerator.GetHexString(64, lowercase: true),
            AutoOpenCheckout = autoOpen && checkoutEnabled
        };

        return this.SimpleView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> OrderStatus(
        [FromBody] GuestOrderStatusRequest? request,
        CancellationToken cancellationToken)
    {
        var paddle = await paddleSettingsProvider.GetAsync();
        if (paddle.IsSandbox)
        {
            var canUseSandboxCheckout = User.Identity?.IsAuthenticated == true &&
                                        (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
            if (!canUseSandboxCheckout)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    found = false,
                    fulfilled = false,
                    status = "SandboxRestricted",
                    codes = Array.Empty<string>()
                });
            }
        }

        if (request == null || string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return BadRequest(new { found = false, fulfilled = false, status = "InvalidRequest", codes = Array.Empty<string>() });
        }

        var trimmedTxId = request.TransactionId.Trim();

        var order = await db.CommerceOrders
            .AsNoTracking()
            .FirstOrDefaultAsync(
                o => o.Environment == paddle.Environment &&
                     o.Channel == LicenseIssueChannel.Paddle &&
                     o.ProviderTransactionId == trimmedTxId,
                cancellationToken);

        var hasLookupCredential = User.Identity?.IsAuthenticated == true ||
                                  (request.ClaimToken?.Trim().Length ?? 0) >= 24;
        if (order == null &&
            paddle.IsApiConfigured &&
            hasLookupCredential &&
            PaddleWebhookService.IsValidPaddleTransactionId(trimmedTxId))
        {
            var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var synced = await paddleWebhookService.TrySyncTransactionFromApiAsync(
                trimmedTxId,
                paddle,
                remoteIp,
                CancellationToken.None);
            if (synced)
            {
                order = await db.CommerceOrders
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        o => o.Environment == paddle.Environment &&
                             o.Channel == LicenseIssueChannel.Paddle &&
                             o.ProviderTransactionId == trimmedTxId,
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
                codes = Array.Empty<string>()
            });
        }

        var currentUserId = User.Identity?.IsAuthenticated == true
            ? userManager.GetUserId(User)
            : null;
        var authorizedByClaim = PaddleWebhookService.VerifyClaimToken(order.ClaimTokenHash, request.ClaimToken);
        var authorizedByUser = !string.IsNullOrWhiteSpace(currentUserId) &&
                               string.Equals(order.UserId, currentUserId, StringComparison.Ordinal);

        if (!authorizedByClaim && !authorizedByUser)
        {
            // Return identical pending response so unauthorized callers cannot enumerate transaction IDs.
            return Json(new
            {
                found = false,
                fulfilled = false,
                status = "Pending",
                codes = Array.Empty<string>()
            });
        }

        var orderLicenseCodes = await db.LicenseCodes
            .AsNoTracking()
            .Where(c => c.CommerceOrderId == order.Id)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

        var activeLicenses = order.Status is CommerceOrderStatus.Fulfilled or CommerceOrderStatus.PartiallyRefunded
            ? orderLicenseCodes
                .Where(c => c.Status == LicenseCodeStatus.Issued)
                .Select(c => new
                {
                    id = c.Id,
                    code = LicenseCodeFormatter.FormatDisplay(c.Code)
                })
                .ToArray()
            : [];
        var activeCodes = activeLicenses.Select(c => c.code).ToArray();

        var supportExpiry = orderLicenseCodes
            .Where(c => c.Status == LicenseCodeStatus.Issued && c.SupportExpiresAtUtc.HasValue)
            .Select(c => c.SupportExpiresAtUtc!.Value)
            .OrderByDescending(d => d)
            .FirstOrDefault();

        return Json(new
        {
            found = true,
            fulfilled = order.Status == CommerceOrderStatus.Fulfilled && activeCodes.Length > 0,
            status = order.Status.ToString(),
            codes = activeCodes,
            licenses = activeLicenses,
            customerEmail = order.CustomerEmail,
            emailSent = order.DeliveryEmailSentAtUtc.HasValue,
            boundToAccount = !string.IsNullOrWhiteSpace(order.UserId),
            supportExpiresAtUtc = supportExpiry == default ? (DateTime?)null : supportExpiry
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Certificate(
        [FromForm] GuestCertificateRequest? request,
        CancellationToken cancellationToken)
    {
        var paddle = await paddleSettingsProvider.GetAsync();
        if (paddle.IsSandbox)
        {
            var canUseSandboxCheckout = User.Identity?.IsAuthenticated == true &&
                                        (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
            if (!canUseSandboxCheckout)
            {
                return Forbid();
            }
        }

        if (request == null || string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return BadRequest();
        }

        var trimmedTxId = request.TransactionId.Trim();
        var order = await db.CommerceOrders
            .AsNoTracking()
            .FirstOrDefaultAsync(
                o => o.Environment == paddle.Environment &&
                     o.Channel == LicenseIssueChannel.Paddle &&
                     o.ProviderTransactionId == trimmedTxId,
                cancellationToken);

        if (order == null)
        {
            return NotFound();
        }

        var currentUser = User.Identity?.IsAuthenticated == true
            ? await userManager.GetUserAsync(User)
            : null;
        var authorizedByClaim = PaddleWebhookService.VerifyClaimToken(order.ClaimTokenHash, request.ClaimToken);
        var authorizedByUser = currentUser != null &&
                               string.Equals(order.UserId, currentUser.Id, StringComparison.Ordinal);

        if (!authorizedByClaim && !authorizedByUser)
        {
            return NotFound();
        }

        if (order.Status is not (CommerceOrderStatus.Fulfilled or CommerceOrderStatus.PartiallyRefunded))
        {
            return NotFound();
        }

        var activeLicenses = await db.LicenseCodes
            .AsNoTracking()
            .Where(c => c.CommerceOrderId == order.Id && c.Status == LicenseCodeStatus.Issued)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);
        var license = request.LicenseId > 0
            ? activeLicenses.FirstOrDefault(c => c.Id == request.LicenseId)
            : activeLicenses.FirstOrDefault();

        if (license == null)
        {
            return NotFound();
        }

        var holderName = !string.IsNullOrWhiteSpace(currentUser?.DisplayName)
            ? currentUser.DisplayName
            : order.CustomerEmail;

        var model = CertificateViewModel.FromLicense(
            license: license,
            poolOptions: poolOptions.Value,
            holderName: holderName,
            isSandboxOrder: order.Environment == CommerceEnvironment.Sandbox,
            backUrl: Url.Action(nameof(Index), "Buy") ?? "/Buy",
            backLabel: "Back to Checkout");

        return View("~/Views/Shared/LicenseCertificate.cshtml", model);
    }

    public static bool ShouldShowMobileWeChatPayHint(CultureInfo? culture, string? userAgent)
    {
        if (culture == null ||
            !string.Equals(culture.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(userAgent))
        {
            return false;
        }

        return userAgent.Contains("Android", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("iPod", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("Mobile", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("MicroMessenger", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("HarmonyOS", StringComparison.OrdinalIgnoreCase) ||
               userAgent.Contains("Windows Phone", StringComparison.OrdinalIgnoreCase);
    }
}
