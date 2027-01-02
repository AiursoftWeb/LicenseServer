using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.FileStorage;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Services.Support;

public sealed record SupportQuotaSummary(
    bool HasActiveSupport,
    DateTime? SupportExpiresAtUtc,
    DateTime? CurrentYearStartUtc,
    DateTime? CurrentYearEndUtc,
    int UrgentUsed,
    int UrgentLimit,
    int StandardUsed,
    int StandardLimit,
    int BillingMonthlyUsed = 0,
    int BillingMonthlyLimit = SupportTicketService.MonthlyBillingTicketQuota,
    int BillingOpenCount = 0,
    int BillingOpenLimit = SupportTicketService.MaxOpenBillingTickets,
    DateTime? BillingMonthResetAtUtc = null)
{
    public int UrgentRemaining => Math.Max(0, UrgentLimit - UrgentUsed);
    public int StandardRemaining => Math.Max(0, StandardLimit - StandardUsed);
    public int BillingMonthlyRemaining => Math.Max(0, BillingMonthlyLimit - BillingMonthlyUsed);
    public bool CanSubmitBillingTicket => BillingMonthlyRemaining > 0 && BillingOpenCount < BillingOpenLimit;
}

public enum SupportOperationCode
{
    None = 0,
    TicketCreated = 1,
    ReplySent = 2,
    TicketResolved = 3,
    SubjectRequired = 4,
    SubjectTooLong = 5,
    DescriptionRequired = 6,
    DescriptionTooLong = 7,
    InvalidAttachmentPath = 8,
    AttachmentNotFound = 9,
    SupportNotActive = 10,
    UrgentQuotaExceeded = 11,
    StandardQuotaExceeded = 12,
    DeviceNotFound = 13,
    ReplyRequired = 14,
    ReplyTooLong = 15,
    TicketNotFound = 16,
    TicketClosed = 17,
    BillingMonthlyQuotaExceeded = 18,
    BillingOpenLimitExceeded = 19,
    OrderTransactionIdTooLong = 20,
    CheckoutEmailTooLong = 21,
    CheckoutEmailInvalid = 22,
    DeviceOrCodeHintTooLong = 23,
    InvalidCategory = 24
}

public sealed record SupportOperationResult(
    bool Success,
    string Message,
    SupportTicket? Ticket = null,
    SupportOperationCode Code = SupportOperationCode.None,
    int? Limit = null);

public sealed record SupportEscalationSweepResult(
    int EscalatedCount,
    int PendingIncidentCreationsSucceeded,
    int PendingSeveritySyncsSucceeded,
    int SyncFailureCount);

public class SupportTicketService(
    TemplateDbContext db,
    StorageService storageService,
    IAlertCenterSettingsProvider settingsProvider,
    ISupportAlertCenterClient alertCenter,
    ILogger<SupportTicketService> logger,
    ServiceTaskQueue? taskQueue = null) : IScopedDependency
{
    public const string SupportEmailQueueName = "Support Ticket Emails";
    public const string AttachmentSubfolder = "support-attachments";
    public const string AllowedAttachmentExtensions = "png jpg jpeg webp gif txt log pdf zip tar gz xz json";
    public const int MaxAttachmentSizeInMb = 25;
    public const int AnnualUrgentQuota = 4;
    public const int AnnualStandardQuota = 25;
    public const int MonthlyBillingTicketQuota = 4;
    public const int MaxOpenBillingTickets = 2;

    private const string TicketCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    // SECURITY INVARIANT (MR !76): Never upload all customers' private support attachments into a single
    // shared vault folder. StorageService preserves original filenames (e.g. journalctl.log), so a shared
    // folder lets an attacker reference another user's attachment path and obtain a signed download token
    // on their own ticket details page (cross-user IDOR). Keep uploads isolated per user/staff ID and
    // always pass the caller's subfolder into ValidateAttachmentPath.
    public static string GetUserAttachmentSubfolder(string userId)
    {
        return $"{AttachmentSubfolder}/users/{SanitizePathSegment(userId)}";
    }

    public static string GetStaffAttachmentSubfolder(string staffUserId)
    {
        return $"{AttachmentSubfolder}/staff/{SanitizePathSegment(staffUserId)}";
    }

    private static string SanitizePathSegment(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new ArgumentException("User identifier cannot be empty.", nameof(raw));
        }

        var sanitized = new string(raw.Trim()
            .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_')
            .ToArray());

        if (string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or "..")
        {
            throw new ArgumentException("User identifier produced an invalid path segment.", nameof(raw));
        }

        return sanitized;
    }

    public static (bool HasActiveSupport, DateTime? SegmentStartUtc, DateTime? SegmentEndUtc, DateTime? CurrentYearStartUtc, DateTime? CurrentYearEndUtc)
        ComputeSupportWindow(IEnumerable<LicenseCode> ownedCodes, DateTime nowUtc)
    {
        var validCodes = ownedCodes
            .Where(c => c.Status == LicenseCodeStatus.Issued && c.SupportStartAtUtc.HasValue)
            .OrderBy(c => c.SupportStartAtUtc!.Value)
            .ToList();

        if (validCodes.Count == 0)
        {
            return (false, null, null, null, null);
        }

        DateTime? segmentStart = null;
        DateTime? segmentEnd = null;
        foreach (var code in validCodes)
        {
            var start = code.SupportStartAtUtc!.Value;
            if (segmentEnd.HasValue && segmentEnd.Value > start)
            {
                segmentEnd = segmentEnd.Value.AddYears(1);
            }
            else
            {
                segmentStart = start;
                segmentEnd = start.AddYears(1);
            }
        }

        if (!segmentStart.HasValue || !segmentEnd.HasValue || segmentEnd.Value <= nowUtc)
        {
            return (false, segmentStart, segmentEnd, null, null);
        }

        var yearStart = segmentStart.Value;
        while (yearStart.AddYears(1) <= nowUtc && yearStart.AddYears(1) < segmentEnd.Value)
        {
            yearStart = yearStart.AddYears(1);
        }

        var yearEnd = yearStart.AddYears(1);
        if (yearEnd > segmentEnd.Value)
        {
            yearEnd = segmentEnd.Value;
        }

        return (true, segmentStart, segmentEnd, yearStart, yearEnd);
    }

    public async Task<SupportQuotaSummary> CalculateSupportQuotaAsync(
        string userId,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var billingMonthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var billingMonthEnd = billingMonthStart.AddMonths(1);

        var billingMonthlyUsed = await db.SupportTickets
            .AsNoTracking()
            .CountAsync(t => t.UserId == userId &&
                             t.Category == SupportTicketCategory.BillingAndAccount &&
                             t.CreatedAtUtc >= billingMonthStart &&
                             t.CreatedAtUtc < billingMonthEnd,
                cancellationToken);

        var billingOpenCount = await db.SupportTickets
            .AsNoTracking()
            .CountAsync(t => t.UserId == userId &&
                             t.Category == SupportTicketCategory.BillingAndAccount &&
                             t.Status != SupportTicketStatus.Resolved &&
                             t.Status != SupportTicketStatus.Closed,
                cancellationToken);

        var ownedCodes = await db.LicenseCodes
            .AsNoTracking()
            .Where(c => c.OwnerUserId == userId)
            .ToListAsync(cancellationToken);

        var (hasActive, _, segmentEnd, yearStart, yearEnd) = ComputeSupportWindow(ownedCodes, now);
        if (!hasActive || !yearStart.HasValue || !yearEnd.HasValue)
        {
            return new SupportQuotaSummary(
                HasActiveSupport: false,
                SupportExpiresAtUtc: segmentEnd,
                CurrentYearStartUtc: null,
                CurrentYearEndUtc: null,
                UrgentUsed: 0,
                UrgentLimit: AnnualUrgentQuota,
                StandardUsed: 0,
                StandardLimit: AnnualStandardQuota,
                BillingMonthlyUsed: billingMonthlyUsed,
                BillingMonthlyLimit: MonthlyBillingTicketQuota,
                BillingOpenCount: billingOpenCount,
                BillingOpenLimit: MaxOpenBillingTickets,
                BillingMonthResetAtUtc: billingMonthEnd);
        }

        var yearTickets = await db.SupportTickets
            .AsNoTracking()
            .Where(t => t.UserId == userId &&
                        t.Category == SupportTicketCategory.Technical &&
                        t.CreatedAtUtc >= yearStart.Value &&
                        t.CreatedAtUtc < yearEnd.Value)
            .Select(t => t.Priority)
            .ToListAsync(cancellationToken);

        var urgentUsed = yearTickets.Count(p => p == SupportTicketPriority.Urgent);
        var standardUsed = yearTickets.Count(p => p == SupportTicketPriority.Standard);

        return new SupportQuotaSummary(
            HasActiveSupport: true,
            SupportExpiresAtUtc: segmentEnd,
            CurrentYearStartUtc: yearStart,
            CurrentYearEndUtc: yearEnd,
            UrgentUsed: urgentUsed,
            UrgentLimit: AnnualUrgentQuota,
            StandardUsed: standardUsed,
            StandardLimit: AnnualStandardQuota,
            BillingMonthlyUsed: billingMonthlyUsed,
            BillingMonthlyLimit: MonthlyBillingTicketQuota,
            BillingOpenCount: billingOpenCount,
            BillingOpenLimit: MaxOpenBillingTickets,
            BillingMonthResetAtUtc: billingMonthEnd);
    }

    public (bool Valid, string? NormalizedPath, string? FileName, string? ErrorMessage, SupportOperationCode ErrorCode) ValidateAttachmentPath(
        string? rawAttachmentPath,
        string? requiredSubfolder = null)
    {
        if (string.IsNullOrWhiteSpace(rawAttachmentPath))
        {
            return (true, null, null, null, SupportOperationCode.None);
        }

        var effectiveSubfolder = string.IsNullOrWhiteSpace(requiredSubfolder)
            ? AttachmentSubfolder
            : requiredSubfolder.Trim().Replace('\\', '/').Trim('/');
        if (string.IsNullOrWhiteSpace(effectiveSubfolder))
        {
            return (false, null, null, "Invalid attachment path.", SupportOperationCode.InvalidAttachmentPath);
        }

        var trimmed = rawAttachmentPath.Trim().Replace('\\', '/');
        if (!trimmed.StartsWith(effectiveSubfolder + "/", StringComparison.Ordinal))
        {
            return (false, null, null, "Invalid attachment path.", SupportOperationCode.InvalidAttachmentPath);
        }

        try
        {
            var physicalPath = storageService.GetVaultSubfolderFilePhysicalPath(trimmed, effectiveSubfolder);
            if (!File.Exists(physicalPath))
            {
                return (false, null, null, "The uploaded attachment could not be found. Please upload it again.", SupportOperationCode.AttachmentNotFound);
            }

            var fileName = Path.GetFileName(trimmed);
            if (fileName.Length > 256)
            {
                fileName = fileName[..256];
            }

            return (true, trimmed, fileName, null, SupportOperationCode.None);
        }
        catch (ArgumentException)
        {
            return (false, null, null, "Invalid attachment path.", SupportOperationCode.InvalidAttachmentPath);
        }
    }

    public async Task<SupportOperationResult> CreateTicketAsync(
        User customer,
        string subject,
        SupportTicketPriority priority,
        string content,
        int? licenseActivationId = null,
        string? systemVersion = null,
        string? attachmentPath = null,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default,
        SupportTicketCategory category = SupportTicketCategory.Technical,
        string? orderTransactionId = null,
        string? checkoutEmail = null,
        string? deviceOrCodeHint = null,
        string? customerLocale = null)
    {
        if (!Enum.IsDefined(category))
        {
            return new SupportOperationResult(false, "Please select a valid ticket category.", Code: SupportOperationCode.InvalidCategory);
        }

        var trimmedSubject = subject.Trim();
        var trimmedContent = content.Trim();
        if (string.IsNullOrWhiteSpace(trimmedSubject))
        {
            return new SupportOperationResult(false, "Subject is required.", Code: SupportOperationCode.SubjectRequired);
        }

        if (trimmedSubject.Length > 200)
        {
            return new SupportOperationResult(false, "Subject cannot exceed 200 characters.", Code: SupportOperationCode.SubjectTooLong);
        }

        if (string.IsNullOrWhiteSpace(trimmedContent))
        {
            return new SupportOperationResult(false, "Problem description is required.", Code: SupportOperationCode.DescriptionRequired);
        }

        if (trimmedContent.Length > 8000)
        {
            return new SupportOperationResult(false, "Description cannot exceed 8000 characters.", Code: SupportOperationCode.DescriptionTooLong);
        }

        var attachmentCheck = ValidateAttachmentPath(attachmentPath, GetUserAttachmentSubfolder(customer.Id));
        if (!attachmentCheck.Valid)
        {
            return new SupportOperationResult(false, attachmentCheck.ErrorMessage!, Code: attachmentCheck.ErrorCode);
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var quota = await CalculateSupportQuotaAsync(customer.Id, now, cancellationToken);

        SupportTicketPriority effectivePriority;
        DateTime supportYearStart;
        LicenseActivation? relatedDevice = null;
        string? cleanSystemVersion = null;
        string? cleanOrderTxId = null;
        string? cleanCheckoutEmail = null;
        string? cleanDeviceOrCodeHint = null;

        if (category == SupportTicketCategory.Technical)
        {
            if (!quota.HasActiveSupport || !quota.CurrentYearStartUtc.HasValue)
            {
                return new SupportOperationResult(
                    false,
                    "An active AnduinOS 2 Pro Official Support plan is required for technical support tickets. You can still submit a Billing & Account ticket.",
                    Code: SupportOperationCode.SupportNotActive);
            }

            if (priority == SupportTicketPriority.Urgent && quota.UrgentRemaining <= 0)
            {
                return new SupportOperationResult(
                    false,
                    $"You have used all {quota.UrgentLimit} urgent support requests for your current support year.",
                    Code: SupportOperationCode.UrgentQuotaExceeded,
                    Limit: quota.UrgentLimit);
            }

            if (priority == SupportTicketPriority.Standard && quota.StandardRemaining <= 0)
            {
                return new SupportOperationResult(
                    false,
                    $"You have used all {quota.StandardLimit} standard support requests for your current support year.",
                    Code: SupportOperationCode.StandardQuotaExceeded,
                    Limit: quota.StandardLimit);
            }

            if (licenseActivationId.HasValue)
            {
                relatedDevice = await db.LicenseActivations
                    .AsNoTracking()
                    .Include(a => a.LicenseCode)
                    .FirstOrDefaultAsync(
                        a => a.Id == licenseActivationId.Value && a.LicenseCode.OwnerUserId == customer.Id,
                        cancellationToken);

                if (relatedDevice == null)
                {
                    return new SupportOperationResult(false, "The selected device was not found under your account.", Code: SupportOperationCode.DeviceNotFound);
                }
            }

            effectivePriority = priority;
            supportYearStart = quota.CurrentYearStartUtc.Value;
            cleanSystemVersion = string.IsNullOrWhiteSpace(systemVersion) ? null : Truncate(systemVersion.Trim(), 128);
        }
        else
        {
            // Billing & Account tickets are open to all signed-in users, forced to Standard / Sev3,
            // and capped at 4 per UTC calendar month and 2 concurrent open tickets.
            effectivePriority = SupportTicketPriority.Standard;

            if (quota.BillingMonthlyRemaining <= 0)
            {
                return new SupportOperationResult(
                    false,
                    $"You have used all {quota.BillingMonthlyLimit} billing and account tickets for this month.",
                    Code: SupportOperationCode.BillingMonthlyQuotaExceeded,
                    Limit: quota.BillingMonthlyLimit);
            }

            if (quota.BillingOpenCount >= quota.BillingOpenLimit)
            {
                return new SupportOperationResult(
                    false,
                    $"You already have {quota.BillingOpenLimit} open billing and account tickets. Please reply to an existing ticket or wait until one is resolved.",
                    Code: SupportOperationCode.BillingOpenLimitExceeded,
                    Limit: quota.BillingOpenLimit);
            }

            var trimmedOrderTx = orderTransactionId?.Trim();
            if (!string.IsNullOrEmpty(trimmedOrderTx))
            {
                if (trimmedOrderTx.Length > 128)
                {
                    return new SupportOperationResult(false, "Order or transaction ID cannot exceed 128 characters.", Code: SupportOperationCode.OrderTransactionIdTooLong);
                }

                cleanOrderTxId = trimmedOrderTx;
            }

            var trimmedCheckoutEmail = checkoutEmail?.Trim();
            if (!string.IsNullOrEmpty(trimmedCheckoutEmail))
            {
                if (trimmedCheckoutEmail.Length > 256)
                {
                    return new SupportOperationResult(false, "Checkout email cannot exceed 256 characters.", Code: SupportOperationCode.CheckoutEmailTooLong);
                }

                if (!MailAddress.TryCreate(trimmedCheckoutEmail, out var parsed) ||
                    !parsed.Address.Equals(trimmedCheckoutEmail, StringComparison.OrdinalIgnoreCase) ||
                    !trimmedCheckoutEmail.Contains('.'))
                {
                    return new SupportOperationResult(false, "Please enter a valid checkout or PayPal email address.", Code: SupportOperationCode.CheckoutEmailInvalid);
                }

                cleanCheckoutEmail = trimmedCheckoutEmail;
            }

            var trimmedHint = deviceOrCodeHint?.Trim();
            if (!string.IsNullOrEmpty(trimmedHint))
            {
                if (trimmedHint.Length > 64)
                {
                    return new SupportOperationResult(false, "Device ID or activation code hint cannot exceed 64 characters.", Code: SupportOperationCode.DeviceOrCodeHintTooLong);
                }

                cleanDeviceOrCodeHint = trimmedHint;
            }

            supportYearStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        }

        var initialSeverity = SupportTicket.GetInitialSeverity(category, effectivePriority);
        var ticketNumber = await GenerateUniqueTicketNumberAsync(now, cancellationToken);
        var displayName = ResolveDisplayName(customer);

        var normalizedLocale = OrderEmailService.NormalizeLocale(customerLocale ?? CultureInfo.CurrentUICulture.Name);

        var ticket = new SupportTicket
        {
            TicketNumber = ticketNumber,
            UserId = customer.Id,
            LicenseActivationId = relatedDevice?.Id,
            Category = category,
            Priority = effectivePriority,
            Status = SupportTicketStatus.Open,
            Subject = trimmedSubject,
            SystemVersion = cleanSystemVersion,
            OrderTransactionId = cleanOrderTxId,
            CheckoutEmail = cleanCheckoutEmail,
            DeviceOrCodeHint = cleanDeviceOrCodeHint,
            CustomerLocale = normalizedLocale,
            SupportYearStartUtc = supportYearStart,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            AwaitingSupportSinceUtc = now,
            AlertCenterLevel = initialSeverity,
            IsEscalated = false,
            AlertCenterReportId = Guid.NewGuid()
        };

        var initialMessage = new SupportTicketMessage
        {
            SupportTicket = ticket,
            AuthorUserId = customer.Id,
            AuthorDisplayNameSnapshot = displayName,
            IsFromStaff = false,
            IsInternalNote = false,
            Content = trimmedContent,
            AttachmentPath = attachmentCheck.NormalizedPath,
            AttachmentFileName = attachmentCheck.FileName,
            CreatedAtUtc = now
        };

        db.SupportTickets.Add(ticket);
        db.SupportTicketMessages.Add(initialMessage);
        await db.SaveChangesAsync(cancellationToken);

        EnqueueTicketCreatedEmail(ticket, initialMessage.Id);
        await TryCreateAlertCenterIncidentAsync(ticket, trimmedContent, customer, relatedDevice, now, cancellationToken);

        return new SupportOperationResult(true, $"Support ticket {ticket.TicketNumber} has been created.", ticket, SupportOperationCode.TicketCreated);
    }

    public async Task<SupportOperationResult> AddCustomerReplyAsync(
        int ticketId,
        User customer,
        string content,
        string? attachmentPath = null,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default,
        string? customerLocale = null)
    {
        var trimmedContent = content.Trim();
        if (string.IsNullOrWhiteSpace(trimmedContent))
        {
            return new SupportOperationResult(false, "Reply message cannot be empty.", Code: SupportOperationCode.ReplyRequired);
        }

        if (trimmedContent.Length > 8000)
        {
            return new SupportOperationResult(false, "Reply message cannot exceed 8000 characters.", Code: SupportOperationCode.ReplyTooLong);
        }

        var attachmentCheck = ValidateAttachmentPath(attachmentPath, GetUserAttachmentSubfolder(customer.Id));
        if (!attachmentCheck.Valid)
        {
            return new SupportOperationResult(false, attachmentCheck.ErrorMessage!, Code: attachmentCheck.ErrorCode);
        }

        var ticket = await db.SupportTickets
            .Include(t => t.User)
            .Include(t => t.LicenseActivation)
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.UserId == customer.Id, cancellationToken);

        if (ticket == null)
        {
            return new SupportOperationResult(false, "Support ticket not found.", Code: SupportOperationCode.TicketNotFound);
        }

        if (ticket.Status == SupportTicketStatus.Closed)
        {
            return new SupportOperationResult(false, "This ticket is closed and cannot accept new replies.", ticket, SupportOperationCode.TicketClosed);
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var displayName = ResolveDisplayName(customer);

        db.SupportTicketMessages.Add(new SupportTicketMessage
        {
            SupportTicketId = ticket.Id,
            AuthorUserId = customer.Id,
            AuthorDisplayNameSnapshot = displayName,
            IsFromStaff = false,
            IsInternalNote = false,
            Content = trimmedContent,
            AttachmentPath = attachmentCheck.NormalizedPath,
            AttachmentFileName = attachmentCheck.FileName,
            CreatedAtUtc = now
        });

        ticket.Status = SupportTicketStatus.Open;
        ticket.AwaitingSupportSinceUtc ??= now;
        ticket.ResolvedAtUtc = null;
        ticket.UpdatedAtUtc = now;
        var refreshedLocale = OrderEmailService.NormalizeLocale(customerLocale ?? CultureInfo.CurrentUICulture.Name);
        if (!string.IsNullOrWhiteSpace(refreshedLocale))
        {
            ticket.CustomerLocale = refreshedLocale;
        }

        await db.SaveChangesAsync(cancellationToken);

        await TrySyncCustomerReplyToAlertCenterAsync(ticket, displayName, trimmedContent, attachmentCheck.FileName, now, cancellationToken);

        return new SupportOperationResult(true, "Your reply has been sent.", ticket, SupportOperationCode.ReplySent);
    }

    public async Task<SupportOperationResult> ResolveByCustomerAsync(
        int ticketId,
        User customer,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var ticket = await db.SupportTickets
            .FirstOrDefaultAsync(t => t.Id == ticketId && t.UserId == customer.Id, cancellationToken);

        if (ticket == null)
        {
            return new SupportOperationResult(false, "Support ticket not found.", Code: SupportOperationCode.TicketNotFound);
        }

        if (ticket.Status == SupportTicketStatus.Closed)
        {
            return new SupportOperationResult(false, "This ticket is already closed.", ticket, SupportOperationCode.TicketClosed);
        }

        var now = nowUtc ?? DateTime.UtcNow;
        ticket.Status = SupportTicketStatus.Resolved;
        ticket.AwaitingSupportSinceUtc = null;
        ticket.ResolvedAtUtc = now;
        ticket.UpdatedAtUtc = now;

        await db.SaveChangesAsync(cancellationToken);

        await TrySyncStatusToAlertCenterAsync(
            ticket,
            SupportTicketStatus.Resolved,
            $"Marked as resolved by customer {ResolveDisplayName(customer)}.",
            now,
            cancellationToken);

        return new SupportOperationResult(true, "Ticket marked as resolved.", ticket, SupportOperationCode.TicketResolved);
    }

    public async Task<SupportOperationResult> AddStaffReplyAsync(
        int ticketId,
        User staffUser,
        string content,
        bool isInternalNote,
        SupportTicketStatus? targetStatus = null,
        string? attachmentPath = null,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default,
        string? customerLocale = null)
    {
        var trimmedContent = content.Trim();
        if (string.IsNullOrWhiteSpace(trimmedContent))
        {
            return new SupportOperationResult(false, "Reply message cannot be empty.");
        }

        if (trimmedContent.Length > 8000)
        {
            return new SupportOperationResult(false, "Reply message cannot exceed 8000 characters.");
        }

        var attachmentCheck = ValidateAttachmentPath(attachmentPath, GetStaffAttachmentSubfolder(staffUser.Id));
        if (!attachmentCheck.Valid)
        {
            return new SupportOperationResult(false, attachmentCheck.ErrorMessage!);
        }

        var ticket = await db.SupportTickets
            .Include(t => t.User)
            .Include(t => t.LicenseActivation)
            .FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);

        if (ticket == null)
        {
            return new SupportOperationResult(false, "Support ticket not found.");
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var staffDisplayName = ResolveDisplayName(staffUser);

        var staffMessage = new SupportTicketMessage
        {
            SupportTicketId = ticket.Id,
            AuthorUserId = staffUser.Id,
            AuthorDisplayNameSnapshot = staffDisplayName,
            IsFromStaff = true,
            IsInternalNote = isInternalNote,
            Content = trimmedContent,
            AttachmentPath = attachmentCheck.NormalizedPath,
            AttachmentFileName = attachmentCheck.FileName,
            CreatedAtUtc = now
        };
        db.SupportTicketMessages.Add(staffMessage);

        ticket.UpdatedAtUtc = now;

        if (!isInternalNote)
        {
            ticket.FirstAgentReplyAtUtc ??= now;
            ticket.AssignedToUserId ??= staffUser.Id;

            var nextStatus = targetStatus ?? SupportTicketStatus.WaitingForCustomer;
            ApplyStatusTransition(ticket, nextStatus, now);
        }

        await db.SaveChangesAsync(cancellationToken);

        if (!isInternalNote)
        {
            EnqueueStaffReplyEmail(ticket, staffMessage.Id);
        }

        await TrySyncStaffReplyToAlertCenterAsync(
            ticket,
            staffDisplayName,
            trimmedContent,
            isInternalNote,
            attachmentCheck.FileName,
            now,
            cancellationToken);

        return new SupportOperationResult(
            true,
            isInternalNote ? "Internal note added." : "Reply sent to customer.",
            ticket);
    }

    public async Task<SupportOperationResult> UpdateTicketStatusAsync(
        int ticketId,
        SupportTicketStatus newStatus,
        User staffUser,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var ticket = await db.SupportTickets
            .Include(t => t.User)
            .Include(t => t.LicenseActivation)
            .FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);

        if (ticket == null)
        {
            return new SupportOperationResult(false, "Support ticket not found.");
        }

        var previousStatus = ticket.Status;
        var now = nowUtc ?? DateTime.UtcNow;
        ApplyStatusTransition(ticket, newStatus, now);
        ticket.UpdatedAtUtc = now;

        await db.SaveChangesAsync(cancellationToken);

        if (previousStatus != newStatus &&
            newStatus is SupportTicketStatus.Resolved or SupportTicketStatus.Closed)
        {
            EnqueueTicketStatusUpdatedEmail(ticket, newStatus, now);
        }

        await TrySyncStatusToAlertCenterAsync(
            ticket,
            newStatus,
            $"Ticket status changed to {newStatus} by {ResolveDisplayName(staffUser)}.",
            now,
            cancellationToken);

        return new SupportOperationResult(true, $"Ticket status updated to {newStatus}.", ticket);
    }

    public async Task<SupportOperationResult> AssignTicketAsync(
        int ticketId,
        string? assigneeUserId,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var ticket = await db.SupportTickets
            .FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);

        if (ticket == null)
        {
            return new SupportOperationResult(false, "Support ticket not found.");
        }

        if (!string.IsNullOrWhiteSpace(assigneeUserId))
        {
            var exists = await db.Users.AnyAsync(u => u.Id == assigneeUserId, cancellationToken);
            if (!exists)
            {
                return new SupportOperationResult(false, "Selected staff user was not found.");
            }

            ticket.AssignedToUserId = assigneeUserId;
        }
        else
        {
            ticket.AssignedToUserId = null;
        }

        ticket.UpdatedAtUtc = nowUtc ?? DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        return new SupportOperationResult(true, "Ticket assignment updated.", ticket);
    }

    public async Task<SupportOperationResult> RetryAlertCenterSyncAsync(
        int ticketId,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        if (!await alertCenter.IsConfiguredAsync())
        {
            return new SupportOperationResult(false, "AlertCenter integration is not enabled or configured.");
        }

        var ticket = await db.SupportTickets
            .Include(t => t.User)
            .Include(t => t.LicenseActivation)
            .Include(t => t.Messages.OrderBy(m => m.CreatedAtUtc))
            .FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);

        if (ticket == null)
        {
            return new SupportOperationResult(false, "Support ticket not found.");
        }

        var now = nowUtc ?? DateTime.UtcNow;
        if (!ticket.AlertCenterIncidentId.HasValue)
        {
            var firstContent = ticket.Messages.FirstOrDefault()?.Content ?? ticket.Subject;
            var created = await TryCreateAlertCenterIncidentAsync(
                ticket,
                firstContent,
                ticket.User,
                ticket.LicenseActivation,
                now,
                cancellationToken);

            return created
                ? new SupportOperationResult(true, "AlertCenter incident created and synced.", ticket)
                : new SupportOperationResult(false, $"AlertCenter sync failed: {ticket.AlertCenterLastError}", ticket);
        }

        var synced = await TrySyncSeverityToAlertCenterAsync(
            ticket,
            $"Manual AlertCenter severity sync for ticket {ticket.TicketNumber} (level: {ticket.AlertCenterLevel}).",
            now,
            cancellationToken);

        return synced
            ? new SupportOperationResult(true, "AlertCenter incident synchronized.", ticket)
            : new SupportOperationResult(false, $"AlertCenter sync failed: {ticket.AlertCenterLastError}", ticket);
    }

    /// <summary>
    /// Periodic SLA sweep:
    /// 1. Escalates open tickets waiting unhandled beyond the configured threshold (default 8h):
    ///    - Standard: sev3 -> sev2
    ///    - Urgent:   sev2 -> sev1
    /// 2. Creates missing AlertCenter incidents for open/active tickets that failed initial sync.
    /// 3. Retries severity sync for tickets whose last AlertCenter sync errored.
    /// </summary>
    public async Task<SupportEscalationSweepResult> ProcessEscalationsAndPendingSyncsAsync(
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var settings = await settingsProvider.GetAsync();
        var threshold = settings.EscalationThreshold;
        var cutoff = now - threshold;
        var alertCenterConfigured = await alertCenter.IsConfiguredAsync();

        var escalatedCount = 0;
        var pendingCreated = 0;
        var pendingSeveritySynced = 0;
        var syncFailures = 0;

        // 1. Escalate overdue open Technical tickets only (Standard sev3 -> sev2, Urgent sev2 -> sev1).
        // Billing & Account tickets remain fixed at sev3 and never auto-escalate.
        var overdueTickets = await db.SupportTickets
            .Include(t => t.User)
            .Include(t => t.LicenseActivation)
            .Where(t => t.Category == SupportTicketCategory.Technical &&
                        t.Status == SupportTicketStatus.Open &&
                        !t.IsEscalated &&
                        t.AwaitingSupportSinceUtc.HasValue &&
                        t.AwaitingSupportSinceUtc.Value <= cutoff)
            .ToListAsync(cancellationToken);

        foreach (var ticket in overdueTickets)
        {
            var previousLevel = ticket.AlertCenterLevel;
            var targetLevel = SupportTicket.GetEscalatedSeverity(ticket.Priority);

            ticket.AlertCenterLevel = targetLevel;
            ticket.IsEscalated = true;
            ticket.EscalatedAtUtc = now;
            ticket.UpdatedAtUtc = now;
            escalatedCount++;

            await db.SaveChangesAsync(cancellationToken);

            logger.LogWarning(
                "Support ticket {TicketNumber} (Priority={Priority}) exceeded {Hours:N1}h SLA waiting since {WaitingSince:O}. Escalated {OldLevel} -> {NewLevel}.",
                ticket.TicketNumber,
                ticket.Priority,
                threshold.TotalHours,
                ticket.AwaitingSupportSinceUtc,
                previousLevel,
                targetLevel);

            if (alertCenterConfigured && ticket.AlertCenterIncidentId.HasValue)
            {
                var reason =
                    $"Support ticket {ticket.TicketNumber} ({ticket.Priority}) has been waiting unanswered for over {threshold.TotalHours:0.#} hours. Auto-escalating from {previousLevel} to {targetLevel}.";
                var ok = await TrySyncSeverityToAlertCenterAsync(ticket, reason, now, cancellationToken);
                if (!ok)
                {
                    syncFailures++;
                }
            }
        }

        if (!alertCenterConfigured)
        {
            return new SupportEscalationSweepResult(escalatedCount, pendingCreated, pendingSeveritySynced, syncFailures);
        }

        // 2. Retry creating missing AlertCenter incidents for non-closed/non-resolved tickets.
        var missingIncidentTickets = await db.SupportTickets
            .Include(t => t.User)
            .Include(t => t.LicenseActivation)
            .Include(t => t.Messages.OrderBy(m => m.CreatedAtUtc))
            .Where(t => t.AlertCenterIncidentId == null &&
                        t.Status != SupportTicketStatus.Resolved &&
                        t.Status != SupportTicketStatus.Closed)
            .ToListAsync(cancellationToken);

        foreach (var ticket in missingIncidentTickets)
        {
            var firstContent = ticket.Messages.FirstOrDefault()?.Content ?? ticket.Subject;
            var ok = await TryCreateAlertCenterIncidentAsync(
                ticket,
                firstContent,
                ticket.User,
                ticket.LicenseActivation,
                now,
                cancellationToken);

            if (ok)
            {
                pendingCreated++;
            }
            else
            {
                syncFailures++;
            }
        }

        // 3. Retry severity sync for open tickets that previously had a sync error.
        var erroredTickets = await db.SupportTickets
            .Where(t => t.AlertCenterIncidentId != null &&
                        t.AlertCenterLastError != null &&
                        t.Status == SupportTicketStatus.Open)
            .ToListAsync(cancellationToken);

        foreach (var ticket in erroredTickets)
        {
            var reason = $"Retrying AlertCenter severity sync for ticket {ticket.TicketNumber} to {ticket.AlertCenterLevel}.";
            var ok = await TrySyncSeverityToAlertCenterAsync(ticket, reason, now, cancellationToken);
            if (ok)
            {
                pendingSeveritySynced++;
            }
            else
            {
                syncFailures++;
            }
        }

        return new SupportEscalationSweepResult(escalatedCount, pendingCreated, pendingSeveritySynced, syncFailures);
    }

    private static void ApplyStatusTransition(SupportTicket ticket, SupportTicketStatus newStatus, DateTime now)
    {
        ticket.Status = newStatus;
        switch (newStatus)
        {
            case SupportTicketStatus.Open:
                ticket.AwaitingSupportSinceUtc ??= now;
                ticket.ResolvedAtUtc = null;
                ticket.ClosedAtUtc = null;
                break;
            case SupportTicketStatus.InProgress:
            case SupportTicketStatus.WaitingForCustomer:
                ticket.AwaitingSupportSinceUtc = null;
                ticket.ResolvedAtUtc = null;
                ticket.ClosedAtUtc = null;
                break;
            case SupportTicketStatus.Resolved:
                ticket.AwaitingSupportSinceUtc = null;
                ticket.ResolvedAtUtc = now;
                ticket.ClosedAtUtc = null;
                break;
            case SupportTicketStatus.Closed:
                ticket.AwaitingSupportSinceUtc = null;
                ticket.ResolvedAtUtc ??= now;
                ticket.ClosedAtUtc = now;
                break;
        }
    }

    private async Task<bool> TryCreateAlertCenterIncidentAsync(
        SupportTicket ticket,
        string initialContent,
        User? customer,
        LicenseActivation? relatedDevice,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!await alertCenter.IsConfiguredAsync())
        {
            return false;
        }

        try
        {
            ticket.AlertCenterReportId ??= Guid.NewGuid();
            var investigateUrl = await alertCenter.BuildTicketInvestigateUrlAsync(ticket.Id);
            var isBilling = ticket.Category == SupportTicketCategory.BillingAndAccount;
            var categoryLabel = isBilling ? "Billing & Account" : "Technical Support";
            var categoryKey = isBilling ? "billing_and_account" : "technical";

            var descriptionLines = new List<string>
            {
                $"**Ticket**: `{ticket.TicketNumber}`",
                $"**Category**: {categoryLabel}",
                $"**Priority**: {ticket.Priority} (Initial severity: `{ticket.AlertCenterLevel}`)",
                $"**Customer**: {ResolveDisplayName(customer)} ({customer?.Email ?? ticket.UserId})"
            };

            if (isBilling)
            {
                if (!string.IsNullOrWhiteSpace(ticket.OrderTransactionId))
                {
                    descriptionLines.Add($"**Order / Transaction ID**: `{ticket.OrderTransactionId}`");
                }

                if (!string.IsNullOrWhiteSpace(ticket.CheckoutEmail))
                {
                    descriptionLines.Add($"**Checkout / PayPal Email**: `{ticket.CheckoutEmail}`");
                }

                if (!string.IsNullOrWhiteSpace(ticket.DeviceOrCodeHint))
                {
                    descriptionLines.Add($"**Device / Code Hint**: `{ticket.DeviceOrCodeHint}`");
                }

                var lookupKey = !string.IsNullOrWhiteSpace(ticket.OrderTransactionId)
                    ? ticket.OrderTransactionId
                    : ticket.CheckoutEmail;
                if (!string.IsNullOrWhiteSpace(lookupKey))
                {
                    var commerceUrl = await alertCenter.BuildCommerceSearchUrlAsync(lookupKey);
                    if (!string.IsNullOrWhiteSpace(commerceUrl))
                    {
                        descriptionLines.Add($"**Commerce Admin Lookup**: [Search order in Commerce Admin]({commerceUrl})");
                    }
                }
            }
            else
            {
                var deviceLine = relatedDevice != null
                    ? DevicePresentationHelper.GetDisplayName(relatedDevice) + " (" + DevicePresentationHelper.GetHardwareSummary(relatedDevice) + ")"
                    : "Not specified";
                descriptionLines.Add($"**Device**: {deviceLine}");
                if (!string.IsNullOrWhiteSpace(ticket.SystemVersion))
                {
                    descriptionLines.Add($"**System Version**: {ticket.SystemVersion}");
                }
            }

            descriptionLines.Add(string.Empty);
            descriptionLines.Add(initialContent);

            var title = isBilling
                ? Truncate($"[{ticket.TicketNumber}] [Billing] {ticket.Subject}", 200)
                : Truncate($"[{ticket.TicketNumber}] {ticket.Subject}", 200);

            var request = new CreateIncidentRequest
            {
                ReportId = ticket.AlertCenterReportId.Value,
                Title = title,
                Content = Truncate(string.Join("\n", descriptionLines), 4000),
                Level = ticket.AlertCenterLevel,
                OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(ticket.CreatedAtUtc, DateTimeKind.Utc)),
                InvestigateUrl = investigateUrl,
                Metadata = new JObject
                {
                    ["source"] = "licenseserver",
                    ["ticket_id"] = ticket.Id.ToString(),
                    ["ticket_number"] = ticket.TicketNumber,
                    ["category"] = categoryKey,
                    ["priority"] = ticket.Priority.ToString().ToLowerInvariant()
                },
                Context = new JObject
                {
                    ["ticketId"] = ticket.Id,
                    ["ticketNumber"] = ticket.TicketNumber,
                    ["category"] = categoryKey,
                    ["priority"] = ticket.Priority.ToString(),
                    ["customerEmail"] = customer?.Email ?? string.Empty,
                    ["customerName"] = ResolveDisplayName(customer),
                    ["systemVersion"] = ticket.SystemVersion ?? string.Empty,
                    ["orderTransactionId"] = ticket.OrderTransactionId ?? string.Empty,
                    ["checkoutEmail"] = ticket.CheckoutEmail ?? string.Empty,
                    ["deviceOrCodeHint"] = ticket.DeviceOrCodeHint ?? string.Empty
                }
            };

            var response = await alertCenter.CreateIncidentAsync(request);
            ticket.AlertCenterIncidentId = response.IncidentId;
            ticket.AlertCenterLastSyncedAtUtc = now;
            ticket.AlertCenterLastError = null;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to create AlertCenter incident for support ticket {TicketNumber}.", ticket.TicketNumber);
            ticket.AlertCenterLastError = Truncate(ex.Message, 500);
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }
    }

    private async Task TrySyncCustomerReplyToAlertCenterAsync(
        SupportTicket ticket,
        string customerDisplayName,
        string content,
        string? attachmentFileName,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!await alertCenter.IsConfiguredAsync())
        {
            return;
        }

        if (!ticket.AlertCenterIncidentId.HasValue)
        {
            await TryCreateAlertCenterIncidentAsync(ticket, content, ticket.User, ticket.LicenseActivation, now, cancellationToken);
            return;
        }

        try
        {
            var incidentId = ticket.AlertCenterIncidentId.Value;
            var current = await alertCenter.GetIncidentAsync(incidentId);
            if (!IsActiveAlertStatus(current.Incident.Status))
            {
                await alertCenter.ReopenAsync(incidentId, new ReopenIncidentRequest
                {
                    Version = current.Incident.Version,
                    Reason = $"Customer {customerDisplayName} replied on ticket {ticket.TicketNumber}."
                });
            }

            var markdown = $"**Customer Reply ({customerDisplayName})**:\n\n{content}";
            if (!string.IsNullOrWhiteSpace(attachmentFileName))
            {
                markdown += $"\n\n*Attachment uploaded: `{attachmentFileName}`*";
            }

            await alertCenter.CreateCommentAsync(incidentId, new CreateIncidentCommentRequest
            {
                Markdown = Truncate(markdown, 4000)
            });

            ticket.AlertCenterLastSyncedAtUtc = now;
            ticket.AlertCenterLastError = null;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to sync customer reply on ticket {TicketNumber} to AlertCenter.", ticket.TicketNumber);
            ticket.AlertCenterLastError = Truncate(ex.Message, 500);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task TrySyncStaffReplyToAlertCenterAsync(
        SupportTicket ticket,
        string staffDisplayName,
        string content,
        bool isInternalNote,
        string? attachmentFileName,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!await alertCenter.IsConfiguredAsync() || !ticket.AlertCenterIncidentId.HasValue)
        {
            return;
        }

        try
        {
            var incidentId = ticket.AlertCenterIncidentId.Value;
            var prefix = isInternalNote ? "Internal Note" : "Staff Reply";
            var markdown = $"**{prefix} ({staffDisplayName})**:\n\n{content}";
            if (!string.IsNullOrWhiteSpace(attachmentFileName))
            {
                markdown += $"\n\n*Attachment: `{attachmentFileName}`*";
            }

            await alertCenter.CreateCommentAsync(incidentId, new CreateIncidentCommentRequest
            {
                Markdown = Truncate(markdown, 4000)
            });

            if (!isInternalNote)
            {
                await SyncAlertCenterLifecycleStateAsync(
                    incidentId,
                    ticket.Status,
                    $"Staff {staffDisplayName} replied to ticket {ticket.TicketNumber} (status: {ticket.Status}).");
            }

            ticket.AlertCenterLastSyncedAtUtc = now;
            ticket.AlertCenterLastError = null;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to sync staff reply on ticket {TicketNumber} to AlertCenter.", ticket.TicketNumber);
            ticket.AlertCenterLastError = Truncate(ex.Message, 500);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task TrySyncStatusToAlertCenterAsync(
        SupportTicket ticket,
        SupportTicketStatus newStatus,
        string reason,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!await alertCenter.IsConfiguredAsync() || !ticket.AlertCenterIncidentId.HasValue)
        {
            return;
        }

        try
        {
            await SyncAlertCenterLifecycleStateAsync(ticket.AlertCenterIncidentId.Value, newStatus, reason);
            ticket.AlertCenterLastSyncedAtUtc = now;
            ticket.AlertCenterLastError = null;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to sync ticket {TicketNumber} status {Status} to AlertCenter.", ticket.TicketNumber, newStatus);
            ticket.AlertCenterLastError = Truncate(ex.Message, 500);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task<bool> TrySyncSeverityToAlertCenterAsync(
        SupportTicket ticket,
        string reason,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!ticket.AlertCenterIncidentId.HasValue)
        {
            return false;
        }

        try
        {
            var incidentId = ticket.AlertCenterIncidentId.Value;
            var current = await alertCenter.GetIncidentAsync(incidentId);

            if (!IsActiveAlertStatus(current.Incident.Status))
            {
                await alertCenter.ReopenAsync(incidentId, new ReopenIncidentRequest
                {
                    Version = current.Incident.Version,
                    Reason = Truncate(reason, 4000)
                });
                current = await alertCenter.GetIncidentAsync(incidentId);
            }

            if (!string.Equals(current.Incident.Level, ticket.AlertCenterLevel, StringComparison.OrdinalIgnoreCase))
            {
                await alertCenter.ChangeSeverityAsync(incidentId, new ChangeIncidentSeverityRequest
                {
                    Version = current.Incident.Version,
                    Level = ticket.AlertCenterLevel,
                    Reason = Truncate(reason, 4000)
                });

                await alertCenter.CreateCommentAsync(incidentId, new CreateIncidentCommentRequest
                {
                    Markdown = Truncate($"**SLA Escalation**: {reason}", 4000)
                });
            }

            ticket.AlertCenterLastSyncedAtUtc = now;
            ticket.AlertCenterLastError = null;
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to sync severity {Level} for ticket {TicketNumber} to AlertCenter.", ticket.AlertCenterLevel, ticket.TicketNumber);
            ticket.AlertCenterLastError = Truncate(ex.Message, 500);
            await db.SaveChangesAsync(cancellationToken);
            return false;
        }
    }

    private async Task SyncAlertCenterLifecycleStateAsync(Guid incidentId, SupportTicketStatus status, string reason)
    {
        var current = await alertCenter.GetIncidentAsync(incidentId);
        var remoteStatus = current.Incident.Status;

        switch (status)
        {
            case SupportTicketStatus.Open:
                if (!IsActiveAlertStatus(remoteStatus))
                {
                    await alertCenter.ReopenAsync(incidentId, new ReopenIncidentRequest
                    {
                        Version = current.Incident.Version,
                        Reason = Truncate(reason, 4000)
                    });
                }
                break;

            case SupportTicketStatus.InProgress:
            case SupportTicketStatus.WaitingForCustomer:
                if (IsActiveAlertStatus(remoteStatus))
                {
                    await alertCenter.MitigateAsync(incidentId, new MitigateIncidentRequest
                    {
                        Version = current.Incident.Version,
                        Reason = Truncate(reason, 4000)
                    });
                }
                break;

            case SupportTicketStatus.Resolved:
            case SupportTicketStatus.Closed:
                if (!IsResolvedAlertStatus(remoteStatus))
                {
                    await alertCenter.ResolveAsync(incidentId, new ResolveIncidentRequest
                    {
                        Version = current.Incident.Version,
                        Reason = Truncate(reason, 4000)
                    });
                }
                break;
        }
    }

    // AlertCenter Incident.Status values (Aiursoft.AlertCenter.Entities.Incident):
    // "new" (active open), "acked" (legacy active status retained for compatibility), "mitigated", "resolved".
    private const string AlertCenterStatusNew = "new";
    private const string AlertCenterStatusAcked = "acked";
    private const string AlertCenterStatusResolved = "resolved";

    private static bool IsActiveAlertStatus(string? status) =>
        string.Equals(status, AlertCenterStatusNew, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(status, AlertCenterStatusAcked, StringComparison.OrdinalIgnoreCase);

    private static bool IsResolvedAlertStatus(string? status) =>
        string.Equals(status, AlertCenterStatusResolved, StringComparison.OrdinalIgnoreCase);

    private async Task<string> GenerateUniqueTicketNumberAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        var datePrefix = nowUtc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var suffix = new char[6];
        for (var attempt = 0; attempt < 10; attempt++)
        {
            for (var i = 0; i < suffix.Length; i++)
            {
                suffix[i] = TicketCodeAlphabet[RandomNumberGenerator.GetInt32(TicketCodeAlphabet.Length)];
            }

            var candidate = $"SUP-{datePrefix}-{new string(suffix)}";
            var exists = await db.SupportTickets.AnyAsync(t => t.TicketNumber == candidate, cancellationToken);
            if (!exists)
            {
                return candidate;
            }
        }

        return $"SUP-{datePrefix}-{Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()}";
    }

    private static string ResolveDisplayName(User? user)
    {
        if (user == null)
        {
            return "Unknown User";
        }

        if (!string.IsNullOrWhiteSpace(user.DisplayName))
        {
            return user.DisplayName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(user.Email))
        {
            return user.Email.Trim();
        }

        return user.UserName ?? user.Id;
    }

    private void EnqueueTicketCreatedEmail(SupportTicket ticket, int initialMessageId)
    {
        if (taskQueue == null)
        {
            return;
        }

        var ticketId = ticket.Id;
        var ticketNumber = ticket.TicketNumber;
        try
        {
            taskQueue.QueueWithDependency<SupportTicketEmailService>(
                queueName: SupportEmailQueueName,
                taskName: $"Send ticket created email for {ticketNumber}",
                task: service => service.SendTicketCreatedEmailAsync(ticketId, initialMessageId));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to enqueue ticket created email for {TicketNumber}.", ticketNumber);
        }
    }

    private void EnqueueStaffReplyEmail(SupportTicket ticket, int messageId)
    {
        if (taskQueue == null)
        {
            return;
        }

        var ticketId = ticket.Id;
        var ticketNumber = ticket.TicketNumber;
        try
        {
            taskQueue.QueueWithDependency<SupportTicketEmailService>(
                queueName: SupportEmailQueueName,
                taskName: $"Send staff reply email for {ticketNumber}",
                task: service => service.SendStaffReplyEmailAsync(ticketId, messageId));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to enqueue staff reply email for {TicketNumber}.", ticketNumber);
        }
    }

    private void EnqueueTicketStatusUpdatedEmail(SupportTicket ticket, SupportTicketStatus newStatus, DateTime updatedAtUtc)
    {
        if (taskQueue == null)
        {
            return;
        }

        var ticketId = ticket.Id;
        var ticketNumber = ticket.TicketNumber;
        try
        {
            taskQueue.QueueWithDependency<SupportTicketEmailService>(
                queueName: SupportEmailQueueName,
                taskName: $"Send ticket {newStatus} email for {ticketNumber}",
                task: service => service.SendTicketStatusUpdatedEmailAsync(ticketId, newStatus, updatedAtUtc));
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to enqueue ticket status email for {TicketNumber}.", ticketNumber);
        }
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
