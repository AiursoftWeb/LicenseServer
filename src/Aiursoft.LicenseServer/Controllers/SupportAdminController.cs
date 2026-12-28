using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.SupportAdminViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Controllers;

[Authorize]
[LimitPerMin]
public class SupportAdminController(
    UserManager<User> userManager,
    IAuthorizationService authorizationService,
    TemplateDbContext db,
    SupportTicketService supportTicketService,
    ISupportAlertCenterClient alertCenterClient,
    IAlertCenterSettingsProvider alertCenterSettings) : Controller
{
    [Authorize(Policy = AppPermissionNames.CanReadSupportTickets)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Support",
        CascadedLinksIcon = "life-buoy",
        CascadedLinksOrder = 9998,
        LinkText = "Support Queue",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(
        SupportTicketStatus? statusFilter,
        SupportTicketCategory? categoryFilter,
        SupportTicketPriority? priorityFilter,
        bool escalatedOnly,
        string? searchQuery,
        CancellationToken cancellationToken)
    {
        var openCount = await db.SupportTickets.CountAsync(
            t => t.Status == SupportTicketStatus.Open, cancellationToken);
        var escalatedCount = await db.SupportTickets.CountAsync(
            t => t.IsEscalated && t.Status != SupportTicketStatus.Closed && t.Status != SupportTicketStatus.Resolved,
            cancellationToken);
        var urgentOpenCount = await db.SupportTickets.CountAsync(
            t => t.Priority == SupportTicketPriority.Urgent &&
                 t.Status != SupportTicketStatus.Closed &&
                 t.Status != SupportTicketStatus.Resolved,
            cancellationToken);
        var waitingCustomerCount = await db.SupportTickets.CountAsync(
            t => t.Status == SupportTicketStatus.WaitingForCustomer, cancellationToken);

        var query = db.SupportTickets
            .AsNoTracking()
            .Include(t => t.User)
            .Include(t => t.AssignedToUser)
            .Include(t => t.LicenseActivation)
            .AsQueryable();

        if (statusFilter.HasValue)
        {
            query = query.Where(t => t.Status == statusFilter.Value);
        }

        if (categoryFilter.HasValue)
        {
            query = query.Where(t => t.Category == categoryFilter.Value);
        }

        if (priorityFilter.HasValue)
        {
            query = query.Where(t => t.Priority == priorityFilter.Value);
        }

        if (escalatedOnly)
        {
            query = query.Where(t => t.IsEscalated);
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var term = searchQuery.Trim();
            query = query.Where(t =>
                t.TicketNumber.Contains(term) ||
                t.Subject.Contains(term) ||
                (t.OrderTransactionId != null && t.OrderTransactionId.Contains(term)) ||
                (t.CheckoutEmail != null && t.CheckoutEmail.Contains(term)) ||
                (t.DeviceOrCodeHint != null && t.DeviceOrCodeHint.Contains(term)) ||
                (t.User != null && ((t.User.Email != null && t.User.Email.Contains(term)) ||
                                    t.User.DisplayName.Contains(term))));
        }

        var tickets = await query
            .OrderByDescending(t => t.Status == SupportTicketStatus.Open)
            .ThenByDescending(t => t.IsEscalated)
            .ThenByDescending(t => t.Priority)
            .ThenBy(t => t.AwaitingSupportSinceUtc ?? DateTime.MaxValue)
            .ThenByDescending(t => t.UpdatedAtUtc)
            .Take(200)
            .ToListAsync(cancellationToken);

        var settings = await alertCenterSettings.GetAsync();
        var model = new IndexViewModel
        {
            Tickets = tickets,
            StatusFilter = statusFilter,
            CategoryFilter = categoryFilter,
            PriorityFilter = priorityFilter,
            EscalatedOnly = escalatedOnly,
            SearchQuery = searchQuery,
            OpenCount = openCount,
            EscalatedCount = escalatedCount,
            UrgentOpenCount = urgentOpenCount,
            WaitingCustomerCount = waitingCustomerCount,
            EscalationHours = settings.EscalationThreshold.TotalHours,
            AlertCenterConfigured = await alertCenterClient.IsConfiguredAsync(),
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };
        return this.StackView(model);
    }

    [Authorize(Policy = AppPermissionNames.CanReadSupportTickets)]
    [HttpGet]
    public async Task<IActionResult> Details(int id, CancellationToken cancellationToken)
    {
        var ticket = await db.SupportTickets
            .AsNoTracking()
            .Include(t => t.User)
            .Include(t => t.AssignedToUser)
            .Include(t => t.LicenseActivation)
            .Include(t => t.Messages.OrderBy(m => m.CreatedAtUtc))
            .FirstOrDefaultAsync(t => t.Id == id, cancellationToken);

        if (ticket == null)
        {
            return NotFound();
        }

        var canManage = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageSupportTickets)).Succeeded;
        var staffCandidates = await GetStaffCandidatesAsync(ticket.AssignedToUserId, cancellationToken);
        var customerQuota = await supportTicketService.CalculateSupportQuotaAsync(ticket.UserId, cancellationToken: cancellationToken);
        var settings = await alertCenterSettings.GetAsync();
        var incidentUrl = ticket.AlertCenterIncidentId.HasValue
            ? await alertCenterClient.BuildIncidentUrlAsync(ticket.AlertCenterIncidentId.Value)
            : null;

        var currentStaffId = userManager.GetUserId(User);
        var model = new DetailsViewModel
        {
            PageTitle = $"{ticket.TicketNumber} - {ticket.Subject}",
            Ticket = ticket,
            AllMessages = ticket.Messages.OrderBy(m => m.CreatedAtUtc).ToList(),
            CustomerQuota = customerQuota,
            StaffCandidates = staffCandidates,
            AlertCenterIncidentUrl = incidentUrl,
            AlertCenterConfigured = await alertCenterClient.IsConfiguredAsync(),
            CanManage = canManage,
            EscalationHours = settings.EscalationThreshold.TotalHours,
            UploadSubfolder = string.IsNullOrWhiteSpace(currentStaffId)
                ? SupportTicketService.AttachmentSubfolder
                : SupportTicketService.GetStaffAttachmentSubfolder(currentStaffId),
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };
        return this.StackView(model);
    }

    [Authorize(Policy = AppPermissionNames.CanManageSupportTickets)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reply(
        int id,
        string? replyContent,
        bool isInternalNote,
        SupportTicketStatus? targetStatus,
        string? attachmentPath,
        CancellationToken cancellationToken)
    {
        var staffUser = await userManager.GetUserAsync(User);
        if (staffUser == null)
        {
            return Challenge();
        }

        var result = await supportTicketService.AddStaffReplyAsync(
            ticketId: id,
            staffUser: staffUser,
            content: replyContent ?? string.Empty,
            isInternalNote: isInternalNote,
            targetStatus: targetStatus,
            attachmentPath: attachmentPath,
            cancellationToken: cancellationToken);

        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = result.Message;
        return RedirectToAction(nameof(Details), new { id });
    }

    [Authorize(Policy = AppPermissionNames.CanManageSupportTickets)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateStatus(
        int id,
        SupportTicketStatus status,
        CancellationToken cancellationToken)
    {
        var staffUser = await userManager.GetUserAsync(User);
        if (staffUser == null)
        {
            return Challenge();
        }

        var result = await supportTicketService.UpdateTicketStatusAsync(
            ticketId: id,
            newStatus: status,
            staffUser: staffUser,
            cancellationToken: cancellationToken);

        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = result.Message;
        return RedirectToAction(nameof(Details), new { id });
    }

    [Authorize(Policy = AppPermissionNames.CanManageSupportTickets)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Assign(
        int id,
        string? assigneeUserId,
        CancellationToken cancellationToken)
    {
        var result = await supportTicketService.AssignTicketAsync(
            ticketId: id,
            assigneeUserId: assigneeUserId,
            cancellationToken: cancellationToken);

        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = result.Message;
        return RedirectToAction(nameof(Details), new { id });
    }

    [Authorize(Policy = AppPermissionNames.CanManageSupportTickets)]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RetryAlertCenterSync(int id, CancellationToken cancellationToken)
    {
        var result = await supportTicketService.RetryAlertCenterSyncAsync(id, cancellationToken: cancellationToken);
        TempData[result.Success ? "StatusMessage" : "ErrorMessage"] = result.Message;
        return RedirectToAction(nameof(Details), new { id });
    }

    private async Task<List<User>> GetStaffCandidatesAsync(string? currentAssigneeId, CancellationToken cancellationToken)
    {
        var supportRoleIds = await db.RoleClaims
            .AsNoTracking()
            .Where(rc => rc.ClaimType == AppPermissions.Type &&
                         (rc.ClaimValue == AppPermissionNames.CanManageSupportTickets ||
                          rc.ClaimValue == AppPermissionNames.CanReadSupportTickets))
            .Select(rc => rc.RoleId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var staffUserIds = await db.UserRoles
            .AsNoTracking()
            .Where(ur => supportRoleIds.Contains(ur.RoleId))
            .Select(ur => ur.UserId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var currentUserId = userManager.GetUserId(User);
        if (!string.IsNullOrWhiteSpace(currentUserId) && !staffUserIds.Contains(currentUserId))
        {
            staffUserIds.Add(currentUserId);
        }

        if (!string.IsNullOrWhiteSpace(currentAssigneeId) && !staffUserIds.Contains(currentAssigneeId))
        {
            staffUserIds.Add(currentAssigneeId);
        }

        return await db.Users
            .AsNoTracking()
            .Where(u => staffUserIds.Contains(u.Id))
            .OrderBy(u => u.DisplayName)
            .ToListAsync(cancellationToken);
    }
}
