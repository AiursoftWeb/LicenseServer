using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.LicenseServer.Services.Support;

public sealed record SupportEmailSendResult(bool Sent, string? ErrorMessage);

public class SupportTicketEmailService(
    TemplateDbContext db,
    ISmtpSettingsProvider smtpSettingsProvider,
    ISmtpEmailTransport emailTransport,
    IAlertCenterSettingsProvider alertCenterSettingsProvider,
    GlobalSettingsService globalSettings,
    IStringLocalizer<SupportTicketEmailService> localizer,
    ILogger<SupportTicketEmailService> logger) : IScopedDependency
{
    private const int MaxIssueSummaryLength = 1200;

    private sealed class PassthroughLocalizer : IStringLocalizer
    {
        public static readonly PassthroughLocalizer Instance = new();

        public LocalizedString this[string name] => new(name, name, resourceNotFound: false);

        public LocalizedString this[string name, params object[] arguments] =>
            new(name, string.Format(CultureInfo.CurrentUICulture, name, arguments), resourceNotFound: false);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    public async Task<SupportEmailSendResult> SendTicketCreatedEmailAsync(
        int ticketId,
        int initialMessageId,
        CancellationToken cancellationToken = default)
    {
        var ticket = await db.SupportTickets
            .AsNoTracking()
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null)
        {
            return new SupportEmailSendResult(false, "Support ticket not found.");
        }

        var recipient = ResolveAccountRecipient(ticket);
        if (string.IsNullOrWhiteSpace(recipient))
        {
            const string msg = "Ticket owner has no account email address.";
            logger.LogInformation("Skipping ticket created email for {TicketNumber}: {Reason}", ticket.TicketNumber, msg);
            return new SupportEmailSendResult(false, msg);
        }

        var message = await db.SupportTicketMessages
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == initialMessageId && m.SupportTicketId == ticketId, cancellationToken);
        if (message == null)
        {
            return new SupportEmailSendResult(false, "Initial ticket message not found.");
        }

        var smtp = await smtpSettingsProvider.GetAsync();
        if (!smtp.IsConfigured)
        {
            const string msg = "SMTP email delivery is not enabled or configured.";
            logger.LogInformation("Skipping ticket created email for {TicketNumber}: {Reason}", ticket.TicketNumber, msg);
            return new SupportEmailSendResult(false, msg);
        }

        var portalBaseUrl = await ResolvePortalBaseUrlAsync();
        var alertSettings = await alertCenterSettingsProvider.GetAsync();
        var payload = BuildTicketCreatedEmail(
            ticket: ticket,
            recipientEmail: recipient,
            initialMessageContent: message.Content,
            attachmentFileName: message.AttachmentFileName,
            portalBaseUrl: portalBaseUrl,
            fromAddress: smtp.FromAddress,
            escalationHours: alertSettings.EscalationThreshold.TotalHours,
            localizer: localizer,
            configuredFromDisplayName: smtp.FromDisplayName);

        return await DeliverAsync(smtp, payload, ticket.TicketNumber, "ticket created", cancellationToken);
    }

    public async Task<SupportEmailSendResult> SendStaffReplyEmailAsync(
        int ticketId,
        int messageId,
        CancellationToken cancellationToken = default)
    {
        var ticket = await db.SupportTickets
            .AsNoTracking()
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null)
        {
            return new SupportEmailSendResult(false, "Support ticket not found.");
        }

        var recipient = ResolveAccountRecipient(ticket);
        if (string.IsNullOrWhiteSpace(recipient))
        {
            const string msg = "Ticket owner has no account email address.";
            logger.LogInformation("Skipping staff reply email for {TicketNumber}: {Reason}", ticket.TicketNumber, msg);
            return new SupportEmailSendResult(false, msg);
        }

        var reply = await db.SupportTicketMessages
            .AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == messageId && m.SupportTicketId == ticketId, cancellationToken);
        if (reply == null || !reply.IsFromStaff || reply.IsInternalNote)
        {
            return new SupportEmailSendResult(false, "Public staff reply message not found.");
        }

        var smtp = await smtpSettingsProvider.GetAsync();
        if (!smtp.IsConfigured)
        {
            const string msg = "SMTP email delivery is not enabled or configured.";
            logger.LogInformation("Skipping staff reply email for {TicketNumber}: {Reason}", ticket.TicketNumber, msg);
            return new SupportEmailSendResult(false, msg);
        }

        var portalBaseUrl = await ResolvePortalBaseUrlAsync();
        var payload = BuildStaffReplyEmail(
            ticket: ticket,
            recipientEmail: recipient,
            reply: reply,
            portalBaseUrl: portalBaseUrl,
            fromAddress: smtp.FromAddress,
            localizer: localizer,
            configuredFromDisplayName: smtp.FromDisplayName);

        return await DeliverAsync(smtp, payload, ticket.TicketNumber, "staff reply", cancellationToken);
    }

    public async Task<SupportEmailSendResult> SendTicketStatusUpdatedEmailAsync(
        int ticketId,
        SupportTicketStatus newStatus,
        DateTime updatedAtUtc,
        CancellationToken cancellationToken = default)
    {
        if (newStatus is not (SupportTicketStatus.Resolved or SupportTicketStatus.Closed))
        {
            return new SupportEmailSendResult(false, "Only Resolved and Closed status changes trigger email notifications.");
        }

        var ticket = await db.SupportTickets
            .AsNoTracking()
            .Include(t => t.User)
            .FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null)
        {
            return new SupportEmailSendResult(false, "Support ticket not found.");
        }

        var recipient = ResolveAccountRecipient(ticket);
        if (string.IsNullOrWhiteSpace(recipient))
        {
            const string msg = "Ticket owner has no account email address.";
            logger.LogInformation("Skipping ticket status email for {TicketNumber}: {Reason}", ticket.TicketNumber, msg);
            return new SupportEmailSendResult(false, msg);
        }

        var smtp = await smtpSettingsProvider.GetAsync();
        if (!smtp.IsConfigured)
        {
            const string msg = "SMTP email delivery is not enabled or configured.";
            logger.LogInformation("Skipping ticket status email for {TicketNumber}: {Reason}", ticket.TicketNumber, msg);
            return new SupportEmailSendResult(false, msg);
        }

        var portalBaseUrl = await ResolvePortalBaseUrlAsync();
        var payload = BuildStatusUpdatedEmail(
            ticket: ticket,
            recipientEmail: recipient,
            newStatus: newStatus,
            updatedAtUtc: updatedAtUtc,
            portalBaseUrl: portalBaseUrl,
            fromAddress: smtp.FromAddress,
            localizer: localizer,
            configuredFromDisplayName: smtp.FromDisplayName);

        return await DeliverAsync(smtp, payload, ticket.TicketNumber, $"status {newStatus}", cancellationToken);
    }

    public static EmailMessagePayload BuildTicketCreatedEmail(
        SupportTicket ticket,
        string recipientEmail,
        string initialMessageContent,
        string? attachmentFileName,
        string portalBaseUrl,
        string? fromAddress = null,
        double escalationHours = 8d,
        IStringLocalizer? localizer = null,
        string? configuredFromDisplayName = null)
    {
        return RunInTicketCulture(ticket.CustomerLocale, culture =>
            BuildTicketCreatedEmailCore(
                ticket,
                recipientEmail.Trim(),
                initialMessageContent,
                attachmentFileName,
                portalBaseUrl,
                fromAddress,
                escalationHours,
                culture,
                localizer ?? PassthroughLocalizer.Instance,
                configuredFromDisplayName));
    }

    public static EmailMessagePayload BuildStaffReplyEmail(
        SupportTicket ticket,
        string recipientEmail,
        SupportTicketMessage reply,
        string portalBaseUrl,
        string? fromAddress = null,
        IStringLocalizer? localizer = null,
        string? configuredFromDisplayName = null)
    {
        if (reply.IsInternalNote)
        {
            throw new InvalidOperationException("Internal staff notes must never be emailed to customers.");
        }

        return RunInTicketCulture(ticket.CustomerLocale, culture =>
            BuildStaffReplyEmailCore(
                ticket,
                recipientEmail.Trim(),
                reply,
                portalBaseUrl,
                fromAddress,
                culture,
                localizer ?? PassthroughLocalizer.Instance,
                configuredFromDisplayName));
    }

    public static EmailMessagePayload BuildStatusUpdatedEmail(
        SupportTicket ticket,
        string recipientEmail,
        SupportTicketStatus newStatus,
        DateTime updatedAtUtc,
        string portalBaseUrl,
        string? fromAddress = null,
        IStringLocalizer? localizer = null,
        string? configuredFromDisplayName = null)
    {
        return RunInTicketCulture(ticket.CustomerLocale, culture =>
            BuildStatusUpdatedEmailCore(
                ticket,
                recipientEmail.Trim(),
                newStatus,
                updatedAtUtc,
                portalBaseUrl,
                fromAddress,
                culture,
                localizer ?? PassthroughLocalizer.Instance,
                configuredFromDisplayName));
    }

    private static EmailMessagePayload BuildTicketCreatedEmailCore(
        SupportTicket ticket,
        string recipientEmail,
        string initialMessageContent,
        string? attachmentFileName,
        string portalBaseUrl,
        string? fromAddress,
        double escalationHours,
        CultureInfo culture,
        IStringLocalizer loc,
        string? configuredFromDisplayName)
    {
        var isRtl = culture.TextInfo.IsRightToLeft;
        var textAlign = isRtl ? "right" : "left";
        var borderStart = isRtl ? "border-right" : "border-left";
        var ticketUrl = BuildTicketUrl(portalBaseUrl, ticket.Id);
        var cleanSubject = SanitizeOneLine(ticket.Subject);
        var emailSubject = $"[{ticket.TicketNumber}] {cleanSubject}";
        var categoryLabel = LocalizeCategory(ticket.Category, loc);
        var statusLabel = LocalizeStatus(ticket.Status, loc);
        var expectedResponse = FormatExpectedResponse(ticket, escalationHours, loc);
        var submittedText = FormatUtcTimestamp(ticket.CreatedAtUtc);
        var summaryExcerpt = TruncateWithEllipsis(initialMessageContent.Trim(), MaxIssueSummaryLength);

        var leadText = loc["We have received your support request. Our team will review it and reply in the AnduinOS License Center."].Value;
        var ticketIdLabel = loc["Ticket ID"].Value;
        var categoryRowLabel = loc["Category"].Value;
        var expectedResponseLabel = loc["Expected Response"].Value;
        var statusRowLabel = loc["Status"].Value;
        var submittedLabel = loc["Submitted"].Value;
        var yourMessageHeading = loc["Your Message"].Value;
        var attachmentLabel = loc["Attachment"].Value;
        var ctaLabel = loc["View Ticket"].Value;
        var preheader = loc["Ticket {0} received — {1}", ticket.TicketNumber, expectedResponse].Value;

        var text = new StringBuilder();
        text.AppendLine(leadText);
        text.AppendLine();
        text.AppendLine($"{ticketIdLabel}: {ticket.TicketNumber}");
        text.AppendLine($"{categoryRowLabel}: {categoryLabel}");
        text.AppendLine($"{statusRowLabel}: {statusLabel}");
        text.AppendLine($"{expectedResponseLabel}: {expectedResponse}");
        text.AppendLine($"{submittedLabel}: {submittedText}");
        text.AppendLine();
        text.AppendLine($"{yourMessageHeading}:");
        text.AppendLine(summaryExcerpt);
        if (!string.IsNullOrWhiteSpace(attachmentFileName))
        {
            text.AppendLine();
            text.AppendLine($"{attachmentLabel}: {attachmentFileName}");
        }
        text.AppendLine();
        text.AppendLine($"{ctaLabel}: {ticketUrl}");
        text.AppendLine();
        text.AppendLine(loc["Please use the button above to reply in the AnduinOS License Center. Direct replies to this automated email are not monitored."].Value);

        var pills = new StringBuilder();
        AppendCategoryPill(pills, ticket.Category, categoryLabel, isRtl);
        AppendStatusPill(pills, ticket.Status, statusLabel, isRtl);
        if (ticket.Category == SupportTicketCategory.Technical && ticket.Priority == SupportTicketPriority.Urgent)
        {
            AppendUrgentPill(pills, loc["Urgent"].Value, isRtl);
        }

        var detailRows = new StringBuilder();
        AppendDetailRow(detailRows, ticketIdLabel, ticket.TicketNumber, textAlign, forceLtr: true, monospace: true);
        AppendDetailRow(detailRows, categoryRowLabel, categoryLabel, textAlign);
        AppendDetailRow(detailRows, expectedResponseLabel, expectedResponse, textAlign);
        AppendDetailRow(detailRows, submittedLabel, submittedText, textAlign, forceLtr: true);

        var attachmentBlock = !string.IsNullOrWhiteSpace(attachmentFileName)
            ? $$"""
                <div style="margin-top:12px;padding:8px 12px;background-color:#ffffff;border:1px solid #cbd5e1;border-radius:6px;font-size:12px;line-height:1.5;color:#334155;">
                  <strong style="color:#102a43;">{{Encode(attachmentLabel)}}:</strong>
                  <span dir="ltr" style="font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;unicode-bidi:isolate;overflow-wrap:anywhere;word-break:break-word;">{{Encode(attachmentFileName)}}</span>
                </div>
                """
            : string.Empty;

        var contentHtml = $$"""
            <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 20px;table-layout:fixed;border-collapse:collapse;font-size:13px;line-height:1.6;">
              {{detailRows}}
            </table>
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 4px;background-color:#f8fafc;border:1px solid #e2e8f0;{{borderStart}}:4px solid #175cd3;border-radius:8px;">
              <tr>
                <td style="padding:16px 18px;">
                  <div style="margin:0 0 8px;font-size:12px;font-weight:700;letter-spacing:0.02em;color:#526579;">{{Encode(yourMessageHeading)}}</div>
                  <div style="font-size:14px;line-height:1.7;color:#1e293b;overflow-wrap:anywhere;word-break:break-word;">{{FormatMultilineHtml(summaryExcerpt)}}</div>
                  {{attachmentBlock}}
                </td>
              </tr>
            </table>
            """;

        var html = RenderEmailShell(
            culture: culture,
            subject: emailSubject,
            preheader: preheader,
            bannerColor: "#175cd3",
            bannerTitle: loc["AnduinOS Support"].Value,
            ticketNumber: ticket.TicketNumber,
            pillsHtml: pills.ToString(),
            heading: cleanSubject,
            leadText: leadText,
            contentHtml: contentHtml,
            ctaUrl: ticketUrl,
            ctaLabel: ctaLabel,
            ctaColor: "#175cd3",
            loc: loc);

        var threadRootId = BuildThreadRootMessageId(ticket.Id, fromAddress);
        return new EmailMessagePayload(
            ToAddress: recipientEmail,
            Subject: emailSubject,
            TextBody: text.ToString(),
            HtmlBody: html,
            CultureName: culture.Name,
            FromDisplayName: ResolveFromDisplayName(configuredFromDisplayName, loc),
            MessageId: threadRootId);
    }

    private static EmailMessagePayload BuildStaffReplyEmailCore(
        SupportTicket ticket,
        string recipientEmail,
        SupportTicketMessage reply,
        string portalBaseUrl,
        string? fromAddress,
        CultureInfo culture,
        IStringLocalizer loc,
        string? configuredFromDisplayName)
    {
        var isRtl = culture.TextInfo.IsRightToLeft;
        var textAlign = isRtl ? "right" : "left";
        var borderStart = isRtl ? "border-right" : "border-left";
        var isResolvedOrClosed = ticket.Status is SupportTicketStatus.Resolved or SupportTicketStatus.Closed;
        var accentColor = isResolvedOrClosed ? "#15803d" : "#175cd3";
        var ticketUrl = BuildTicketUrl(portalBaseUrl, ticket.Id);
        var cleanSubject = SanitizeOneLine(ticket.Subject);
        var emailSubject = $"Re: [{ticket.TicketNumber}] {cleanSubject}";
        var responderName = string.IsNullOrWhiteSpace(reply.AuthorDisplayNameSnapshot)
            ? loc["AnduinOS Support"].Value
            : reply.AuthorDisplayNameSnapshot.Trim();
        var categoryLabel = LocalizeCategory(ticket.Category, loc);
        var statusLabel = LocalizeStatus(ticket.Status, loc);
        var repliedAtText = FormatUtcTimestamp(reply.CreatedAtUtc);

        var leadText = isResolvedOrClosed
            ? loc["{0} from AnduinOS Support replied and marked your ticket as {1}.", responderName, statusLabel].Value
            : loc["{0} from AnduinOS Support replied to your ticket.", responderName].Value;
        var supportTeamTag = loc["Support Team"].Value;
        var ticketIdLabel = loc["Ticket ID"].Value;
        var categoryRowLabel = loc["Category"].Value;
        var statusRowLabel = loc["Status"].Value;
        var attachmentLabel = loc["Attachment"].Value;
        var attachmentDownloadHint = loc["Sign in to the support portal to download this attachment."].Value;
        var ctaLabel = isResolvedOrClosed
            ? loc["View Ticket"].Value
            : loc["View Ticket & Reply"].Value;
        var reopenHint = ticket.Status == SupportTicketStatus.Resolved
            ? loc["Need more help? Open the ticket in the AnduinOS License Center and post a reply to reopen it."].Value
            : ticket.Status == SupportTicketStatus.Closed
                ? loc["This ticket is now closed. If you need further assistance, you can open a new ticket in the AnduinOS License Center."].Value
                : string.Empty;
        var preheader = TruncateWithEllipsis($"{responderName}: {SanitizeOneLine(reply.Content)}", 140);

        var text = new StringBuilder();
        text.AppendLine(leadText);
        text.AppendLine();
        text.AppendLine($"{responderName} ({repliedAtText}):");
        text.AppendLine(reply.Content.Trim());
        if (!string.IsNullOrWhiteSpace(reply.AttachmentFileName))
        {
            text.AppendLine();
            text.AppendLine($"{attachmentLabel}: {reply.AttachmentFileName} ({attachmentDownloadHint})");
        }
        text.AppendLine();
        text.AppendLine($"{ticketIdLabel}: {ticket.TicketNumber}");
        text.AppendLine($"{categoryRowLabel}: {categoryLabel}");
        text.AppendLine($"{statusRowLabel}: {statusLabel}");
        if (!string.IsNullOrWhiteSpace(reopenHint))
        {
            text.AppendLine();
            text.AppendLine(reopenHint);
        }
        text.AppendLine();
        text.AppendLine($"{ctaLabel}: {ticketUrl}");
        text.AppendLine();
        text.AppendLine(loc["Please use the button above to reply in the AnduinOS License Center. Direct replies to this automated email are not monitored."].Value);

        var pills = new StringBuilder();
        AppendCategoryPill(pills, ticket.Category, categoryLabel, isRtl);
        AppendStatusPill(pills, ticket.Status, statusLabel, isRtl);
        if (ticket.Category == SupportTicketCategory.Technical && ticket.Priority == SupportTicketPriority.Urgent)
        {
            AppendUrgentPill(pills, loc["Urgent"].Value, isRtl);
        }

        var attachmentHtml = !string.IsNullOrWhiteSpace(reply.AttachmentFileName)
            ? $$"""
                <div style="margin-top:16px;padding:10px 14px;background-color:#ffffff;border:1px solid #cbd5e1;border-radius:6px;font-size:13px;line-height:1.55;color:#334155;">
                  <div><strong style="color:#102a43;">{{Encode(attachmentLabel)}}:</strong> <span dir="ltr" style="font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;unicode-bidi:isolate;overflow-wrap:anywhere;word-break:break-word;">{{Encode(reply.AttachmentFileName)}}</span></div>
                  <div style="margin-top:4px;font-size:12px;color:#526579;">{{Encode(attachmentDownloadHint)}}</div>
                </div>
                """
            : string.Empty;

        var detailRows = new StringBuilder();
        AppendDetailRow(detailRows, ticketIdLabel, ticket.TicketNumber, textAlign, forceLtr: true, monospace: true);
        AppendDetailRow(detailRows, categoryRowLabel, categoryLabel, textAlign);
        AppendDetailRow(detailRows, statusRowLabel, statusLabel, textAlign);

        var reopenHintHtml = !string.IsNullOrWhiteSpace(reopenHint)
            ? $"<p style=\"margin:16px 0 0;padding:11px 14px;background-color:#f0fdf4;border:1px solid #bbf7d0;border-radius:8px;font-size:13px;line-height:1.55;color:#166534;\">{Encode(reopenHint)}</p>"
            : string.Empty;

        var oppositeAlign = isRtl ? "left" : "right";
        var nameMargin = isRtl ? "0 0 0 8px" : "0 8px 0 0";
        var bubbleHeaderRadius = isRtl ? "7px 0 0 0" : "0 7px 0 0";
        var bubbleBodyRadius = isRtl ? "0 0 0 7px" : "0 0 7px 0";
        var contentHtml = $$"""
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 20px;background-color:#f8fafc;border:1px solid #cbd5e1;{{borderStart}}:4px solid {{accentColor}};border-radius:8px;border-collapse:separate;border-spacing:0;">
              <tr>
                <td style="padding:12px 18px;background-color:#f1f5f9;border-bottom:1px solid #e2e8f0;border-radius:{{bubbleHeaderRadius}};">
                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;border-collapse:collapse;">
                    <tr>
                      <td style="text-align:{{textAlign}};vertical-align:middle;padding-{{oppositeAlign}}:10px;">
                        <span style="display:inline-block;margin:{{nameMargin}};font-size:14px;font-weight:700;line-height:1.4;color:#102a43;vertical-align:middle;">{{Encode(responderName)}}</span><span style="display:inline-block;margin:2px 0;padding:2px 8px;background-color:#dbeafe;border:1px solid #bfdbfe;border-radius:999px;font-size:11px;font-weight:700;line-height:1.3;color:#1e40af;vertical-align:middle;">{{Encode(supportTeamTag)}}</span>
                      </td>
                      <td style="text-align:{{oppositeAlign}};vertical-align:middle;white-space:nowrap;font-size:12px;color:#526579;">
                        <span dir="ltr" style="unicode-bidi:isolate;">{{Encode(repliedAtText)}}</span>
                      </td>
                    </tr>
                  </table>
                </td>
              </tr>
              <tr>
                <td style="padding:18px;background-color:#f8fafc;border-radius:{{bubbleBodyRadius}};">
                  <div style="font-size:14px;line-height:1.7;color:#1e293b;overflow-wrap:anywhere;word-break:break-word;">{{FormatMultilineHtml(reply.Content.Trim())}}</div>
                  {{attachmentHtml}}
                </td>
              </tr>
            </table>
            <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;table-layout:fixed;border-collapse:collapse;font-size:13px;line-height:1.6;">
              {{detailRows}}
            </table>
            {{reopenHintHtml}}
            """;

        var html = RenderEmailShell(
            culture: culture,
            subject: emailSubject,
            preheader: preheader,
            bannerColor: accentColor,
            bannerTitle: loc["AnduinOS Support"].Value,
            ticketNumber: ticket.TicketNumber,
            pillsHtml: pills.ToString(),
            heading: cleanSubject,
            leadText: leadText,
            contentHtml: contentHtml,
            ctaUrl: ticketUrl,
            ctaLabel: ctaLabel,
            ctaColor: accentColor,
            loc: loc);

        var threadRootId = BuildThreadRootMessageId(ticket.Id, fromAddress);
        var replyMessageId = BuildReplyMessageId(ticket.Id, reply.Id, fromAddress);
        return new EmailMessagePayload(
            ToAddress: recipientEmail,
            Subject: emailSubject,
            TextBody: text.ToString(),
            HtmlBody: html,
            CultureName: culture.Name,
            FromDisplayName: ResolveFromDisplayName(configuredFromDisplayName, loc),
            MessageId: replyMessageId,
            InReplyTo: threadRootId,
            References: threadRootId);
    }

    private static EmailMessagePayload BuildStatusUpdatedEmailCore(
        SupportTicket ticket,
        string recipientEmail,
        SupportTicketStatus newStatus,
        DateTime updatedAtUtc,
        string portalBaseUrl,
        string? fromAddress,
        CultureInfo culture,
        IStringLocalizer loc,
        string? configuredFromDisplayName)
    {
        var isRtl = culture.TextInfo.IsRightToLeft;
        var textAlign = isRtl ? "right" : "left";
        var borderStart = isRtl ? "border-right" : "border-left";
        const string accentColor = "#15803d";
        var ticketUrl = BuildTicketUrl(portalBaseUrl, ticket.Id);
        var cleanSubject = SanitizeOneLine(ticket.Subject);
        var emailSubject = $"Re: [{ticket.TicketNumber}] {cleanSubject}";
        var categoryLabel = LocalizeCategory(ticket.Category, loc);
        var statusLabel = LocalizeStatus(newStatus, loc);
        var updatedAtText = FormatUtcTimestamp(updatedAtUtc);

        var leadText = newStatus == SupportTicketStatus.Resolved
            ? loc["Your support ticket has been marked as resolved by our support team."].Value
            : loc["Your support ticket has been closed by our support team."].Value;
        var statusCardHeading = loc["Status updated to {0}", statusLabel].Value;
        var followUpNote = newStatus == SupportTicketStatus.Resolved
            ? loc["Need more help? Open the ticket in the AnduinOS License Center and post a reply to reopen it."].Value
            : loc["This ticket is now closed. If you need further assistance, you can open a new ticket in the AnduinOS License Center."].Value;
        var ticketIdLabel = loc["Ticket ID"].Value;
        var categoryRowLabel = loc["Category"].Value;
        var statusRowLabel = loc["Status"].Value;
        var updatedLabel = loc["Updated"].Value;
        var ctaLabel = loc["View Ticket"].Value;
        var preheader = $"{statusCardHeading} — {followUpNote}";

        var text = new StringBuilder();
        text.AppendLine(leadText);
        text.AppendLine();
        text.AppendLine($"{ticketIdLabel}: {ticket.TicketNumber}");
        text.AppendLine($"{categoryRowLabel}: {categoryLabel}");
        text.AppendLine($"{statusRowLabel}: {statusLabel}");
        text.AppendLine($"{updatedLabel}: {updatedAtText}");
        text.AppendLine();
        text.AppendLine(followUpNote);
        text.AppendLine();
        text.AppendLine($"{ctaLabel}: {ticketUrl}");
        text.AppendLine();
        text.AppendLine(loc["Please use the button above to reply in the AnduinOS License Center. Direct replies to this automated email are not monitored."].Value);

        var pills = new StringBuilder();
        AppendCategoryPill(pills, ticket.Category, categoryLabel, isRtl);
        AppendStatusPill(pills, newStatus, statusLabel, isRtl);

        var detailRows = new StringBuilder();
        AppendDetailRow(detailRows, ticketIdLabel, ticket.TicketNumber, textAlign, forceLtr: true, monospace: true);
        AppendDetailRow(detailRows, categoryRowLabel, categoryLabel, textAlign);
        AppendDetailRow(detailRows, statusRowLabel, statusLabel, textAlign);
        AppendDetailRow(detailRows, updatedLabel, updatedAtText, textAlign, forceLtr: true);

        var contentHtml = $$"""
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 20px;background-color:#f0fdf4;border:1px solid #bbf7d0;{{borderStart}}:4px solid {{accentColor}};border-radius:8px;">
              <tr>
                <td style="padding:16px 18px;">
                  <div style="margin:0 0 6px;font-size:15px;font-weight:700;color:#14532d;">{{Encode(statusCardHeading)}}</div>
                  <div style="font-size:13px;line-height:1.6;color:#166534;">{{Encode(followUpNote)}}</div>
                </td>
              </tr>
            </table>
            <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;table-layout:fixed;border-collapse:collapse;font-size:13px;line-height:1.6;">
              {{detailRows}}
            </table>
            """;

        var html = RenderEmailShell(
            culture: culture,
            subject: emailSubject,
            preheader: preheader,
            bannerColor: accentColor,
            bannerTitle: loc["AnduinOS Support"].Value,
            ticketNumber: ticket.TicketNumber,
            pillsHtml: pills.ToString(),
            heading: cleanSubject,
            leadText: leadText,
            contentHtml: contentHtml,
            ctaUrl: ticketUrl,
            ctaLabel: ctaLabel,
            ctaColor: accentColor,
            loc: loc);

        var threadRootId = BuildThreadRootMessageId(ticket.Id, fromAddress);
        var statusMessageId = BuildStatusMessageId(ticket.Id, newStatus, updatedAtUtc, fromAddress);
        return new EmailMessagePayload(
            ToAddress: recipientEmail,
            Subject: emailSubject,
            TextBody: text.ToString(),
            HtmlBody: html,
            CultureName: culture.Name,
            FromDisplayName: ResolveFromDisplayName(configuredFromDisplayName, loc),
            MessageId: statusMessageId,
            InReplyTo: threadRootId,
            References: threadRootId);
    }

    private static string RenderEmailShell(
        CultureInfo culture,
        string subject,
        string preheader,
        string bannerColor,
        string bannerTitle,
        string ticketNumber,
        string pillsHtml,
        string heading,
        string leadText,
        string contentHtml,
        string ctaUrl,
        string ctaLabel,
        string ctaColor,
        IStringLocalizer loc)
    {
        var isRtl = culture.TextInfo.IsRightToLeft;
        var dir = isRtl ? "rtl" : "ltr";
        var textAlign = isRtl ? "right" : "left";
        var oppositeAlign = isRtl ? "left" : "right";
        var fallbackIntro = loc["If the button does not work, open this link:"].Value;
        var noReplyFooter = loc["Please use the button above to reply in the AnduinOS License Center. Direct replies to this automated email are not monitored."].Value;
        var brandFooter = loc["AnduinOS License Center"].Value;

        return $$"""
            <!doctype html>
            <html lang="{{Encode(culture.Name)}}" dir="{{dir}}">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{Encode(subject)}}</title></head>
            <body dir="{{dir}}" style="margin:0;padding:0;background-color:#f1f5f9;color:#172b4d;text-align:{{textAlign}};font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,'PingFang SC','Hiragino Sans GB','Microsoft YaHei','Hiragino Kaku Gothic ProN','Yu Gothic','Malgun Gothic','Noto Sans Arabic',Arial,Helvetica,sans-serif;">
            <div style="display:none;max-height:0;overflow:hidden;opacity:0;mso-hide:all;">{{Encode(preheader)}}&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;</div>
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;">
            <tr><td align="center" style="padding:28px 12px;">
            <table role="presentation" width="600" bgcolor="#ffffff" cellspacing="0" cellpadding="0" dir="{{dir}}" style="width:100%;max-width:600px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;box-shadow:0 2px 8px rgba(15,23,42,0.05);text-align:{{textAlign}};">
              <tr>
                <td style="padding:18px 28px;background-color:{{bannerColor}};border-radius:12px 12px 0 0;color:#ffffff;">
                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;border-collapse:collapse;">
                    <tr>
                      <td style="text-align:{{textAlign}};vertical-align:middle;padding-{{oppositeAlign}}:12px;font-size:18px;font-weight:700;line-height:1.25;letter-spacing:-0.01em;color:#ffffff;">
                        {{Encode(bannerTitle)}}
                      </td>
                      <td style="text-align:{{oppositeAlign}};vertical-align:middle;white-space:nowrap;">
                        <span dir="ltr" style="display:inline-block;padding:4px 10px;background-color:rgba(255,255,255,0.16);border:1px solid rgba(255,255,255,0.28);border-radius:6px;font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;font-size:12px;font-weight:700;color:#ffffff;unicode-bidi:isolate;">{{Encode(ticketNumber)}}</span>
                      </td>
                    </tr>
                  </table>
                </td>
              </tr>
              <tr>
                <td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#172b4d;">
                  <div style="margin:0 0 14px;line-height:1.8;">{{pillsHtml}}</div>
                  <h1 style="margin:0 0 10px;font-size:22px;line-height:1.35;color:#102a43;overflow-wrap:anywhere;word-break:break-word;">{{Encode(heading)}}</h1>
                  <p style="margin:0 0 22px;font-size:15px;line-height:1.6;color:#526579;">{{Encode(leadText)}}</p>
                  {{contentHtml}}
                  <div style="margin:24px 0 14px;">
                    <a href="{{Encode(ctaUrl)}}" style="display:inline-block;background-color:{{ctaColor}};border:1px solid {{ctaColor}};padding:12px 24px;color:#ffffff;text-decoration:none;font-size:14px;font-weight:700;line-height:1.25;border-radius:8px;">{{Encode(ctaLabel)}}</a>
                  </div>
                  <p style="margin:0;font-size:12px;line-height:1.6;color:#64748b;">
                    {{Encode(fallbackIntro)}}<br>
                    <a href="{{Encode(ctaUrl)}}" dir="ltr" style="color:{{ctaColor}};text-decoration:underline;overflow-wrap:anywhere;word-break:break-all;unicode-bidi:isolate;">{{Encode(ctaUrl)}}</a>
                  </p>
                </td>
              </tr>
              <tr>
                <td style="padding:16px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;border-radius:0 0 12px 12px;font-size:12px;line-height:1.6;color:#526579;">
                  <div>{{Encode(noReplyFooter)}}</div>
                  <div style="margin-top:6px;color:#64748b;">{{Encode(brandFooter)}} &middot; <span dir="ltr" style="font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;unicode-bidi:isolate;">{{Encode(ticketNumber)}}</span></div>
                </td>
              </tr>
            </table>
            </td></tr>
            </table>
            </body>
            </html>
            """;
    }

    private async Task<SupportEmailSendResult> DeliverAsync(
        SmtpSettings smtp,
        EmailMessagePayload payload,
        string ticketNumber,
        string eventKind,
        CancellationToken cancellationToken)
    {
        try
        {
            await emailTransport.SendAsync(smtp, payload, cancellationToken);
            logger.LogInformation(
                "Sent support ticket {EventKind} email for {TicketNumber} to {Recipient} (locale={Locale}).",
                eventKind,
                ticketNumber,
                payload.ToAddress,
                payload.CultureName);
            return new SupportEmailSendResult(true, null);
        }
        catch (Exception ex)
        {
            var err = Truncate($"SMTP delivery failed: {ex.Message}", 500);
            logger.LogWarning(
                ex,
                "Failed to send support ticket {EventKind} email for {TicketNumber} to {Recipient}.",
                eventKind,
                ticketNumber,
                payload.ToAddress);
            return new SupportEmailSendResult(false, err);
        }
    }

    private async Task<string> ResolvePortalBaseUrlAsync()
    {
        var portalBaseUrl = (await globalSettings.GetSettingValueAsync(SettingsMap.AlertCenterPublicBaseUrl))
            .Trim()
            .TrimEnd('/');
        return string.IsNullOrWhiteSpace(portalBaseUrl)
            ? "https://licenses.anduinos.com"
            : portalBaseUrl;
    }

    // Security invariant: Always notify the authenticated account owner's email (ticket.User.Email),
    // never the user-typed CheckoutEmail field.
    private static string? ResolveAccountRecipient(SupportTicket ticket)
    {
        var email = ticket.User?.Email?.Trim();
        return string.IsNullOrWhiteSpace(email) ? null : email;
    }

    private static string BuildTicketUrl(string portalBaseUrl, int ticketId)
    {
        var cleanBase = string.IsNullOrWhiteSpace(portalBaseUrl)
            ? "https://licenses.anduinos.com"
            : portalBaseUrl.Trim().TrimEnd('/');
        return $"{cleanBase}/MySupport/Details/{ticketId}";
    }

    private static string BuildThreadRootMessageId(int ticketId, string? fromAddress)
    {
        var host = ResolveMessageIdHost(fromAddress);
        return $"<support.ticket.{ticketId}@{host}>";
    }

    private static string BuildReplyMessageId(int ticketId, int messageId, string? fromAddress)
    {
        var host = ResolveMessageIdHost(fromAddress);
        return $"<support.ticket.{ticketId}.msg.{messageId}@{host}>";
    }

    private static string BuildStatusMessageId(int ticketId, SupportTicketStatus status, DateTime updatedAtUtc, string? fromAddress)
    {
        var host = ResolveMessageIdHost(fromAddress);
        return $"<support.ticket.{ticketId}.status.{status.ToString().ToLowerInvariant()}.{updatedAtUtc.Ticks}@{host}>";
    }

    private static string ResolveMessageIdHost(string? fromAddress)
    {
        if (!string.IsNullOrWhiteSpace(fromAddress) &&
            MailAddress.TryCreate(fromAddress.Trim(), out var parsed) &&
            !string.IsNullOrWhiteSpace(parsed.Host))
        {
            return parsed.Host.ToLowerInvariant();
        }

        return "licenses.anduinos.com";
    }

    private static string LocalizeCategory(SupportTicketCategory category, IStringLocalizer loc) =>
        category == SupportTicketCategory.BillingAndAccount
            ? loc["Billing & Account"].Value
            : loc["Technical Support"].Value;

    private static string LocalizeStatus(SupportTicketStatus status, IStringLocalizer loc) => status switch
    {
        SupportTicketStatus.Open => loc["Open"].Value,
        SupportTicketStatus.InProgress => loc["In Progress"].Value,
        SupportTicketStatus.WaitingForCustomer => loc["Waiting for Customer"].Value,
        SupportTicketStatus.Resolved => loc["Resolved"].Value,
        SupportTicketStatus.Closed => loc["Closed"].Value,
        _ => status.ToString()
    };

    private static string FormatExpectedResponse(SupportTicket ticket, double escalationHours, IStringLocalizer loc)
    {
        if (ticket.Category == SupportTicketCategory.BillingAndAccount)
        {
            return loc["Standard queue · Billing & Account support"].Value;
        }

        if (ticket.Priority == SupportTicketPriority.Urgent)
        {
            var hoursText = escalationHours > 0
                ? escalationHours.ToString("0.#", CultureInfo.InvariantCulture)
                : "8";
            return loc["Urgent priority · Auto-escalates after {0}h without reply", hoursText].Value;
        }

        return loc["Standard queue · Official Pro support"].Value;
    }

    private static void AppendCategoryPill(StringBuilder html, SupportTicketCategory category, string label, bool isRtl)
    {
        var (bg, border, fg) = category == SupportTicketCategory.BillingAndAccount
            ? ("#f1f5f9", "#cbd5e1", "#334155")
            : ("#eff6ff", "#bfdbfe", "#1d4ed8");
        AppendPill(html, label, bg, border, fg, isRtl);
    }

    private static void AppendStatusPill(StringBuilder html, SupportTicketStatus status, string label, bool isRtl)
    {
        var (bg, border, fg) = status switch
        {
            SupportTicketStatus.Resolved or SupportTicketStatus.Closed => ("#dcfce7", "#86efac", "#166534"),
            SupportTicketStatus.WaitingForCustomer => ("#fefce8", "#fde047", "#854d0e"),
            SupportTicketStatus.InProgress => ("#f1f5f9", "#cbd5e1", "#334155"),
            _ => ("#eff6ff", "#bfdbfe", "#1d4ed8")
        };
        AppendPill(html, label, bg, border, fg, isRtl);
    }

    private static void AppendUrgentPill(StringBuilder html, string label, bool isRtl)
    {
        AppendPill(html, label, "#fee2e2", "#fecaca", "#991b1b", isRtl);
    }

    private static void AppendPill(StringBuilder html, string label, string bg, string border, string fg, bool isRtl)
    {
        var margin = isRtl ? "2px 0 2px 6px" : "2px 6px 2px 0";
        html.Append(
            $"<span style=\"display:inline-block;margin:{margin};padding:3px 10px;background-color:{bg};border:1px solid {border};border-radius:999px;color:{fg};font-size:12px;font-weight:700;line-height:1.4;\">{Encode(label)}</span>");
    }

    private static void AppendDetailRow(
        StringBuilder html,
        string label,
        string value,
        string textAlign,
        bool forceLtr = false,
        bool monospace = false)
    {
        var encoded = Encode(value);
        var fontCss = monospace
            ? "font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;font-weight:700;"
            : string.Empty;
        var inner = forceLtr
            ? $"<span dir=\"ltr\" style=\"unicode-bidi:isolate;{fontCss}\">{encoded}</span>"
            : monospace
                ? $"<span style=\"{fontCss}\">{encoded}</span>"
                : encoded;

        html.AppendLine("<tr>");
        html.AppendLine($"<th scope=\"row\" style=\"width:36%;padding:9px 12px;text-align:{textAlign};vertical-align:top;background-color:#f1f5f9;color:#334155;border:1px solid #e2e8f0;font-weight:600;overflow-wrap:anywhere;word-break:break-word;\">{Encode(label)}</th>");
        html.AppendLine($"<td style=\"padding:9px 12px;text-align:{textAlign};vertical-align:top;background-color:#ffffff;color:#102a43;border:1px solid #e2e8f0;overflow-wrap:anywhere;word-break:break-word;\">{inner}</td>");
        html.AppendLine("</tr>");
    }

    private static string ResolveFromDisplayName(string? configuredFromDisplayName, IStringLocalizer loc)
    {
        var trimmed = configuredFromDisplayName?.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            string.Equals(trimmed, "AnduinOS License Center", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "AnduinOS Licensing Center", StringComparison.OrdinalIgnoreCase))
        {
            return loc["AnduinOS License Center"].Value;
        }

        return trimmed;
    }

    private static T RunInTicketCulture<T>(string? customerLocale, Func<CultureInfo, T> action)
    {
        var culture = OrderEmailService.ResolveEmailCulture(customerLocale);
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            return action(culture);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static string FormatUtcTimestamp(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

    private static string FormatMultilineHtml(string text) =>
        Encode(text).Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "<br>");

    private static string SanitizeOneLine(string value) =>
        new(value.Trim().Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c).ToArray());

    private static string TruncateWithEllipsis(string value, int maxLength)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        return value[..Math.Max(0, maxLength - 1)].TrimEnd() + "…";
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
