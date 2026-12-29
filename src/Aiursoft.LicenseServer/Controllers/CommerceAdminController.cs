using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.CommerceAdminViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Controllers;

[Authorize]
[LimitPerMin]
public class CommerceAdminController(
    UserManager<User> userManager,
    IAuthorizationService authorizationService,
    TemplateDbContext db,
    IPaddleSettingsProvider paddleSettingsProvider,
    PaddleWebhookService paddleWebhookService) : Controller
{
    [Authorize(Policy = AppPermissionNames.CanReadAllLicenses)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Licensing",
        CascadedLinksIcon = "shield-check",
        CascadedLinksOrder = 9997,
        LinkText = "Commerce & Orders",
        LinkOrder = 3)]
    public async Task<IActionResult> Index(
        CommerceEnvironment? environmentFilter,
        CommerceOrderStatus? statusFilter,
        string? searchQuery,
        CancellationToken cancellationToken)
    {
        var paddleSettings = await paddleSettingsProvider.GetAsync();

        var fulfilledCount = await db.CommerceOrders.CountAsync(o => o.Status == CommerceOrderStatus.Fulfilled, cancellationToken);
        var refundedCount = await db.CommerceOrders.CountAsync(
            o => o.Status == CommerceOrderStatus.Refunded || o.Status == CommerceOrderStatus.PartiallyRefunded,
            cancellationToken);
        var failedCount = await db.CommerceOrders.CountAsync(
            o => o.Status == CommerceOrderStatus.FulfillmentFailed || o.Status == CommerceOrderStatus.Paid,
            cancellationToken);
        var webhookCount = await db.CommerceWebhookEvents.CountAsync(cancellationToken);

        var orderQuery = db.CommerceOrders
            .AsNoTracking()
            .Include(o => o.User)
            .AsQueryable();

        if (environmentFilter.HasValue)
        {
            orderQuery = orderQuery.Where(o => o.Environment == environmentFilter.Value);
        }

        if (statusFilter.HasValue)
        {
            orderQuery = orderQuery.Where(o => o.Status == statusFilter.Value);
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var term = searchQuery.Trim();
            orderQuery = orderQuery.Where(o =>
                o.ProviderTransactionId.Contains(term) ||
                (o.CustomerEmail != null && o.CustomerEmail.Contains(term)) ||
                (o.PayerEmail != null && o.PayerEmail.Contains(term)) ||
                (o.ProviderInvoiceNumber != null && o.ProviderInvoiceNumber.Contains(term)) ||
                (o.User != null && ((o.User.Email != null && o.User.Email.Contains(term)) || o.User.DisplayName.Contains(term))));
        }

        var orders = await orderQuery
            .OrderByDescending(o => o.CreatedAtUtc)
            .Take(100)
            .ToListAsync(cancellationToken);

        if (orders.Count > 0)
        {
            // Avoid LEFT JOIN LicenseCodes via .Include(o => o.LicenseCodes): LicenseCodes has 2M+ rows with
            // sparse nullable CommerceOrderId, so InnoDB's nulls_equal stats plan a full-table hash join.
            // A separate WHERE CommerceOrderId IN (...) query triggers an IX_LicenseCodes_CommerceOrderId range scan.
            var orderIds = orders.Select(o => (int?)o.Id).ToList();
            var linkedCodes = await db.LicenseCodes
                .AsNoTracking()
                .Where(c => orderIds.Contains(c.CommerceOrderId))
                .OrderBy(c => c.Id)
                .ToListAsync(cancellationToken);
            var codesByOrderId = linkedCodes
                .Where(c => c.CommerceOrderId.HasValue)
                .ToLookup(c => c.CommerceOrderId!.Value);
            foreach (var order in orders)
            {
                foreach (var code in codesByOrderId[order.Id])
                {
                    order.LicenseCodes.Add(code);
                }
            }
        }

        var eventQuery = db.CommerceWebhookEvents
            .AsNoTracking()
            .AsQueryable();

        if (environmentFilter.HasValue)
        {
            eventQuery = eventQuery.Where(e => e.Environment == environmentFilter.Value);
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var term = searchQuery.Trim();
            eventQuery = eventQuery.Where(e =>
                e.EventId.Contains(term) ||
                e.EventType.Contains(term) ||
                (e.ProviderTransactionId != null && e.ProviderTransactionId.Contains(term)) ||
                (e.ProviderAdjustmentId != null && e.ProviderAdjustmentId.Contains(term)));
        }

        var events = await eventQuery
            .OrderByDescending(e => e.ReceivedAtUtc)
            .Take(100)
            .ToListAsync(cancellationToken);

        var canIssue = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;

        var model = new IndexViewModel
        {
            PaddleSettings = paddleSettings,
            Orders = orders,
            WebhookEvents = events,
            FulfilledOrdersCount = fulfilledCount,
            RefundedOrdersCount = refundedCount,
            FailedOrdersCount = failedCount,
            WebhookEventsCount = webhookCount,
            EnvironmentFilter = environmentFilter,
            StatusFilter = statusFilter,
            SearchQuery = searchQuery,
            CanIssueLicenses = canIssue,
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };
        return this.StackView(model);
    }

    [Authorize(Policy = AppPermissionNames.CanReadRefundFeedback)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Licensing",
        CascadedLinksIcon = "shield-check",
        CascadedLinksOrder = 9997,
        LinkText = "Refund Feedback",
        LinkOrder = 4)]
    public async Task<IActionResult> RefundFeedback(CancellationToken cancellationToken)
    {
        var totalCount = await db.RefundFeedbacks.CountAsync(cancellationToken);
        var withContactCount = await db.RefundFeedbacks.CountAsync(
            f => f.OptionalContactEmail != null && f.OptionalContactEmail != "",
            cancellationToken);

        var feedbacks = await db.RefundFeedbacks
            .AsNoTracking()
            .OrderByDescending(f => f.SubmittedAtUtc)
            .Take(200)
            .ToListAsync(cancellationToken);

        var reasonCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var fb in feedbacks)
        {
            foreach (var key in RefundFeedbackService.ParseReasonKeys(fb.ReasonTags))
            {
                reasonCounts[key] = reasonCounts.GetValueOrDefault(key) + 1;
            }
        }

        var canReadAllLicenses = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReadAllLicenses)).Succeeded;

        var model = new RefundFeedbackIndexViewModel
        {
            Feedbacks = feedbacks,
            TotalCount = totalCount,
            WithContactEmailCount = withContactCount,
            ReasonCounts = reasonCounts,
            CanReadAllLicenses = canReadAllLicenses
        };
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanIssueLicenses)]
    public async Task<IActionResult> RetryFulfillment(int id, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await paddleWebhookService.RetryFulfillmentAsync(id, user.Id, remoteIp, cancellationToken);
        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = result.Message;
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanIssueLicenses)]
    public async Task<IActionResult> ResendEmail(int id, string? locale = null, CancellationToken cancellationToken = default)
    {
        var result = await paddleWebhookService.ResendOrderEmailAsync(id, locale, cancellationToken);
        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = result.Message;
        return RedirectToAction(nameof(Index));
    }
}
