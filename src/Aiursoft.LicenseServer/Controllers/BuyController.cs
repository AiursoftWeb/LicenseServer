using System.Security.Cryptography;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.BuyViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Controllers;

public sealed class GuestOrderStatusRequest
{
    public string? TransactionId { get; set; }

    public string? ClaimToken { get; set; }
}

[AllowAnonymous]
[LimitPerMin]
public class BuyController(
    UserManager<User> userManager,
    TemplateDbContext db,
    IPaddleSettingsProvider paddleSettingsProvider) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Index(bool autoOpen = false)
    {
        var paddle = await paddleSettingsProvider.GetAsync();
        User? currentUser = null;
        if (User.Identity?.IsAuthenticated == true)
        {
            currentUser = await userManager.GetUserAsync(User);
        }

        var model = new IndexViewModel
        {
            IsSignedIn = currentUser != null,
            PaddleCheckoutEnabled = paddle.IsCheckoutConfigured,
            PaddleIsSandbox = paddle.IsSandbox,
            PaddleEnvironmentName = paddle.EnvironmentName,
            PaddleClientToken = paddle.IsCheckoutConfigured ? paddle.ClientToken : null,
            PaddleProPriceId = paddle.IsCheckoutConfigured ? paddle.ProPriceId : null,
            CurrentUserId = currentUser?.Id,
            CurrentUserEmail = currentUser?.Email,
            InitialClaimToken = RandomNumberGenerator.GetHexString(64, lowercase: true),
            AutoOpenCheckout = autoOpen && paddle.IsCheckoutConfigured
        };

        return this.SimpleView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> OrderStatus(
        [FromBody] GuestOrderStatusRequest? request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.TransactionId))
        {
            return BadRequest(new { found = false, fulfilled = false, status = "InvalidRequest", codes = Array.Empty<string>() });
        }

        var paddle = await paddleSettingsProvider.GetAsync();
        var trimmedTxId = request.TransactionId.Trim();

        var order = await db.CommerceOrders
            .AsNoTracking()
            .Include(o => o.LicenseCodes)
            .FirstOrDefaultAsync(
                o => o.Environment == paddle.Environment &&
                     o.Channel == LicenseIssueChannel.Paddle &&
                     o.ProviderTransactionId == trimmedTxId,
                cancellationToken);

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

        var activeCodes = order.Status is CommerceOrderStatus.Fulfilled or CommerceOrderStatus.PartiallyRefunded
            ? order.LicenseCodes
                .Where(c => c.Status == LicenseCodeStatus.Issued)
                .OrderBy(c => c.Id)
                .Select(c => LicenseCodeFormatter.FormatDisplay(c.Code))
                .ToArray()
            : Array.Empty<string>();

        var supportExpiry = order.LicenseCodes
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
            customerEmail = order.CustomerEmail,
            emailSent = order.DeliveryEmailSentAtUtc.HasValue,
            boundToAccount = !string.IsNullOrWhiteSpace(order.UserId),
            supportExpiresAtUtc = supportExpiry == default ? (DateTime?)null : supportExpiry
        });
    }
}
