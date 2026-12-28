using System.Globalization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.MySupportViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.LicenseServer.Controllers;

[Authorize]
[LimitPerMin]
public class MySupportController(
    UserManager<User> userManager,
    TemplateDbContext db,
    SupportTicketService supportTicketService,
    IAlertCenterSettingsProvider alertCenterSettings,
    IStringLocalizer<MySupportController> localizer) : Controller
{
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 1,
        CascadedLinksGroupName = "Support",
        CascadedLinksIcon = "headphones",
        CascadedLinksOrder = 3,
        LinkText = "My Support Tickets",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var tickets = await db.SupportTickets
            .AsNoTracking()
            .Include(t => t.LicenseActivation)
            .Where(t => t.UserId == user.Id)
            .OrderByDescending(t => t.UpdatedAtUtc)
            .ToListAsync(cancellationToken);

        var quota = await supportTicketService.CalculateSupportQuotaAsync(user.Id, cancellationToken: cancellationToken);
        var settings = await alertCenterSettings.GetAsync();

        var model = new IndexViewModel
        {
            Tickets = tickets,
            Quota = quota,
            EscalationHours = settings.EscalationThreshold.TotalHours,
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };
        return this.StackView(model);
    }

    [HttpGet]
    public async Task<IActionResult> Create(SupportTicketCategory? category, CancellationToken cancellationToken)
    {
        if (category == SupportTicketCategory.BillingAndAccount)
        {
            return RedirectToAction(nameof(CreateBilling));
        }

        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var model = await BuildCreateViewModelAsync(user.Id, new CreateViewModel(), cancellationToken);
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(CreateViewModel model, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        if (!ModelState.IsValid)
        {
            await BuildCreateViewModelAsync(user.Id, model, cancellationToken);
            return this.StackView(model);
        }

        var result = await supportTicketService.CreateTicketAsync(
            customer: user,
            subject: model.Subject,
            priority: model.Priority,
            content: model.Content,
            licenseActivationId: model.LicenseActivationId,
            systemVersion: model.SystemVersion,
            attachmentPath: model.AttachmentPath,
            cancellationToken: cancellationToken,
            category: SupportTicketCategory.Technical);

        if (!result.Success || result.Ticket == null)
        {
            model.ErrorMessage = FormatSupportMessage(result);
            await BuildCreateViewModelAsync(user.Id, model, cancellationToken);
            return this.StackView(model);
        }

        TempData["StatusMessage"] = FormatSupportMessage(result);
        return RedirectToAction(nameof(Details), new { id = result.Ticket.Id });
    }

    [HttpGet]
    public async Task<IActionResult> CreateBilling(CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var model = await BuildCreateBillingViewModelAsync(user.Id, new CreateBillingViewModel(), cancellationToken);
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateBilling(CreateBillingViewModel model, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        if (!ModelState.IsValid)
        {
            await BuildCreateBillingViewModelAsync(user.Id, model, cancellationToken);
            return this.StackView(model);
        }

        var result = await supportTicketService.CreateTicketAsync(
            customer: user,
            subject: model.Subject,
            priority: SupportTicketPriority.Standard,
            content: model.Content,
            attachmentPath: model.AttachmentPath,
            cancellationToken: cancellationToken,
            category: SupportTicketCategory.BillingAndAccount,
            orderTransactionId: model.OrderTransactionId,
            checkoutEmail: model.CheckoutEmail,
            deviceOrCodeHint: model.DeviceOrCodeHint);

        if (!result.Success || result.Ticket == null)
        {
            model.ErrorMessage = FormatSupportMessage(result);
            await BuildCreateBillingViewModelAsync(user.Id, model, cancellationToken);
            return this.StackView(model);
        }

        TempData["StatusMessage"] = FormatSupportMessage(result);
        return RedirectToAction(nameof(Details), new { id = result.Ticket.Id });
    }

    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ticket = await db.SupportTickets
            .AsNoTracking()
            .Include(t => t.LicenseActivation)
            .Include(t => t.AssignedToUser)
            .Include(t => t.Messages.Where(m => !m.IsInternalNote).OrderBy(m => m.CreatedAtUtc))
            .FirstOrDefaultAsync(t => t.Id == id && t.UserId == user.Id, cancellationToken);

        if (ticket == null)
        {
            return NotFound();
        }

        var settings = await alertCenterSettings.GetAsync();
        var model = new DetailsViewModel
        {
            PageTitle = $"{ticket.TicketNumber} - {ticket.Subject}",
            Ticket = ticket,
            PublicMessages = ticket.Messages.Where(m => !m.IsInternalNote).OrderBy(m => m.CreatedAtUtc).ToList(),
            EscalationHours = settings.EscalationThreshold.TotalHours,
            UploadSubfolder = SupportTicketService.GetUserAttachmentSubfolder(user.Id),
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };

        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reply(int id, string? replyContent, string? attachmentPath, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var result = await supportTicketService.AddCustomerReplyAsync(
            ticketId: id,
            customer: user,
            content: replyContent ?? string.Empty,
            attachmentPath: attachmentPath,
            cancellationToken: cancellationToken);

        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = FormatSupportMessage(result);
        return result.Ticket == null
            ? RedirectToAction(nameof(Index))
            : RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkResolved(int id, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var result = await supportTicketService.ResolveByCustomerAsync(id, user, cancellationToken: cancellationToken);
        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = FormatSupportMessage(result);
        return result.Ticket == null
            ? RedirectToAction(nameof(Index))
            : RedirectToAction(nameof(Details), new { id });
    }

    private string FormatSupportMessage(SupportOperationResult result) => result.Code switch
    {
        SupportOperationCode.TicketCreated => string.Format(
            CultureInfo.CurrentUICulture,
            localizer["Support ticket {0} has been created."].Value,
            result.Ticket?.TicketNumber ?? string.Empty),
        SupportOperationCode.ReplySent => localizer["Your reply has been sent."].Value,
        SupportOperationCode.TicketResolved => localizer["Ticket marked as resolved."].Value,
        SupportOperationCode.SubjectRequired => localizer["Please enter a subject for your request."].Value,
        SupportOperationCode.SubjectTooLong => localizer["Subject cannot exceed 200 characters."].Value,
        SupportOperationCode.DescriptionRequired => localizer["Please describe the issue you are experiencing."].Value,
        SupportOperationCode.DescriptionTooLong => localizer["Description cannot exceed 8000 characters."].Value,
        SupportOperationCode.InvalidAttachmentPath => localizer["The uploaded attachment is invalid. Please upload the file again."].Value,
        SupportOperationCode.AttachmentNotFound => localizer["We couldn't find your uploaded attachment. Please upload it again."].Value,
        SupportOperationCode.SupportNotActive => localizer["An active AnduinOS 2 Pro support plan is required for technical support tickets. You can still submit a Billing & Account ticket."].Value,
        SupportOperationCode.BillingMonthlyQuotaExceeded => string.Format(
            CultureInfo.CurrentUICulture,
            localizer["You have used all {0} billing and account tickets for this month. Your allowance resets on the 1st of next month."].Value,
            result.Limit ?? SupportTicketService.MonthlyBillingTicketQuota),
        SupportOperationCode.BillingOpenLimitExceeded => string.Format(
            CultureInfo.CurrentUICulture,
            localizer["You already have {0} open billing and account tickets. Please reply to an existing ticket or wait until one is resolved."].Value,
            result.Limit ?? SupportTicketService.MaxOpenBillingTickets),
        SupportOperationCode.OrderTransactionIdTooLong => localizer["Order or transaction ID cannot exceed 128 characters."].Value,
        SupportOperationCode.CheckoutEmailTooLong => localizer["Checkout email cannot exceed 256 characters."].Value,
        SupportOperationCode.CheckoutEmailInvalid => localizer["Please enter a valid checkout or PayPal email address."].Value,
        SupportOperationCode.DeviceOrCodeHintTooLong => localizer["Device ID or activation code hint cannot exceed 64 characters."].Value,
        SupportOperationCode.InvalidCategory => localizer["Please select a valid ticket category."].Value,
        SupportOperationCode.UrgentQuotaExceeded => string.Format(
            CultureInfo.CurrentUICulture,
            localizer["You have used all {0} urgent support tickets for your current support year."].Value,
            result.Limit ?? SupportTicketService.AnnualUrgentQuota),
        SupportOperationCode.StandardQuotaExceeded => string.Format(
            CultureInfo.CurrentUICulture,
            localizer["You have used all {0} standard support tickets for your current support year."].Value,
            result.Limit ?? SupportTicketService.AnnualStandardQuota),
        SupportOperationCode.DeviceNotFound => localizer["The selected computer was not found under your account."].Value,
        SupportOperationCode.ReplyRequired => localizer["Please enter a reply message before sending."].Value,
        SupportOperationCode.ReplyTooLong => localizer["Reply message cannot exceed 8000 characters."].Value,
        SupportOperationCode.TicketNotFound => localizer["Support ticket not found."].Value,
        SupportOperationCode.TicketClosed => localizer["This ticket is closed and can no longer be updated."].Value,
        _ => result.Success
            ? localizer["Your request has been completed."].Value
            : localizer["Something went wrong while updating your support ticket. Please try again."].Value
    };

    private async Task<CreateBillingViewModel> BuildCreateBillingViewModelAsync(
        string userId,
        CreateBillingViewModel model,
        CancellationToken cancellationToken)
    {
        model.Quota = await supportTicketService.CalculateSupportQuotaAsync(userId, cancellationToken: cancellationToken);
        model.UploadSubfolder = SupportTicketService.GetUserAttachmentSubfolder(userId);
        return model;
    }

    private async Task<CreateViewModel> BuildCreateViewModelAsync(
        string userId,
        CreateViewModel model,
        CancellationToken cancellationToken)
    {
        model.Quota = await supportTicketService.CalculateSupportQuotaAsync(userId, cancellationToken: cancellationToken);
        model.Devices = await db.LicenseActivations
            .AsNoTracking()
            .Include(a => a.LicenseCode)
            .Where(a => a.LicenseCode.OwnerUserId == userId &&
                        a.LicenseCode.Status == LicenseCodeStatus.Issued &&
                        a.IsActive)
            .OrderByDescending(a => a.LastActivatedAtUtc)
            .ToListAsync(cancellationToken);
        model.EscalationHours = (await alertCenterSettings.GetAsync()).EscalationThreshold.TotalHours;
        model.UploadSubfolder = SupportTicketService.GetUserAttachmentSubfolder(userId);
        return model;
    }
}
