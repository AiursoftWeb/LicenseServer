using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.LicenseServer.Services.Commerce;

public sealed record RefundApologyEmailSendResult(bool Sent, string? ErrorMessage);

public class RefundFeedbackEmailService(
    TemplateDbContext db,
    ISmtpSettingsProvider smtpSettingsProvider,
    ISmtpEmailTransport emailTransport,
    GlobalSettingsService globalSettings,
    IStringLocalizer<RefundFeedbackEmailService> localizer,
    ILogger<RefundFeedbackEmailService> logger) : IScopedDependency
{
    private static readonly ConcurrentDictionary<int, byte> InFlightApologyOrders = new();

    private sealed class PassthroughLocalizer : IStringLocalizer
    {
        public static readonly PassthroughLocalizer Instance = new();

        public LocalizedString this[string name] => new(name, name, resourceNotFound: false);

        public LocalizedString this[string name, params object[] arguments] =>
            new(name, string.Format(CultureInfo.CurrentUICulture, name, arguments), resourceNotFound: false);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    public static bool TryAcquireInFlight(int orderId) => InFlightApologyOrders.TryAdd(orderId, 0);

    public static void ReleaseInFlight(int orderId) => InFlightApologyOrders.TryRemove(orderId, out _);

    public async Task<RefundApologyEmailSendResult> SendQueuedRefundApologyEmailAsync(
        int orderId,
        long refundedAmountMinor,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var order = await db.CommerceOrders
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);
            if (order == null ||
                order.Environment != CommerceEnvironment.Live ||
                order.Status != CommerceOrderStatus.Refunded ||
                order.RefundApologyEmailSentAtUtc.HasValue ||
                string.IsNullOrWhiteSpace(order.CustomerEmail))
            {
                return new RefundApologyEmailSendResult(false, "Order is not eligible for a refund apology email.");
            }

            var smtp = await smtpSettingsProvider.GetAsync();
            if (!smtp.IsConfigured)
            {
                const string msg = "SMTP email delivery is not enabled or configured.";
                order.RefundApologyEmailError = msg;
                await db.SaveChangesAsync(cancellationToken);
                logger.LogInformation(
                    "Skipping refund apology email for CommerceOrder #{OrderId} ({TransactionId}): {Reason}",
                    order.Id, order.ProviderTransactionId, msg);
                return new RefundApologyEmailSendResult(false, msg);
            }

            var portalBaseUrl = (await globalSettings.GetSettingValueAsync(SettingsMap.AlertCenterPublicBaseUrl))
                .Trim()
                .TrimEnd('/');
            if (string.IsNullOrWhiteSpace(portalBaseUrl))
            {
                portalBaseUrl = "https://licenses.anduinos.com";
            }

            var now = DateTime.UtcNow;
            var rawToken = RandomNumberGenerator.GetHexString(64, lowercase: true);
            var tokenHash = RefundFeedbackService.ComputeTokenHash(rawToken)!;

            // Persist the token hash before sending SMTP so an immediate click on the email link succeeds immediately.
            order.RefundFeedbackTokenHash = tokenHash;
            order.RefundFeedbackTokenExpiresAtUtc = now.AddDays(RefundFeedbackService.TokenExpiryDays);
            order.UpdatedAtUtc = now;
            await db.SaveChangesAsync(cancellationToken);

            var effectiveRefundedMinor = refundedAmountMinor > 0
                ? refundedAmountMinor
                : order.RefundedMinor > 0
                    ? order.RefundedMinor
                    : order.TotalMinor;

            var payload = BuildRefundApologyEmail(
                order: order,
                refundedAmountMinor: effectiveRefundedMinor,
                feedbackToken: rawToken,
                portalBaseUrl: portalBaseUrl,
                localizer: localizer,
                configuredFromDisplayName: smtp.FromDisplayName,
                approvedAtUtc: order.RefundedAtUtc ?? now);

            try
            {
                await emailTransport.SendAsync(smtp, payload, cancellationToken);
                order.RefundApologyEmailSentAtUtc = DateTime.UtcNow;
                order.RefundApologyEmailError = null;
                order.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);

                logger.LogInformation(
                    "Sent refund apology email for Live CommerceOrder #{OrderId} ({TransactionId}) to {Recipient} (locale={Locale}).",
                    order.Id, order.ProviderTransactionId, payload.ToAddress, payload.CultureName);
                return new RefundApologyEmailSendResult(true, null);
            }
            catch (Exception ex)
            {
                var err = Truncate($"SMTP delivery failed: {ex.Message}", 500);
                order.RefundApologyEmailError = err;
                order.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);

                logger.LogWarning(
                    ex,
                    "Failed to send refund apology email for CommerceOrder #{OrderId} ({TransactionId}) to {Recipient}.",
                    order.Id, order.ProviderTransactionId, payload.ToAddress);
                return new RefundApologyEmailSendResult(false, err);
            }
        }
        finally
        {
            ReleaseInFlight(orderId);
        }
    }

    public static EmailMessagePayload BuildRefundApologyEmail(
        CommerceOrder order,
        long refundedAmountMinor,
        string feedbackToken,
        string portalBaseUrl,
        IStringLocalizer? localizer = null,
        string? configuredFromDisplayName = null,
        DateTime? approvedAtUtc = null)
    {
        var culture = OrderEmailService.ResolveEmailCulture(order.CustomerLocale);
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            return BuildRefundApologyEmailCore(
                order,
                refundedAmountMinor,
                feedbackToken.Trim(),
                portalBaseUrl,
                approvedAtUtc ?? order.RefundedAtUtc ?? DateTime.UtcNow,
                culture,
                localizer ?? PassthroughLocalizer.Instance,
                configuredFromDisplayName);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static EmailMessagePayload BuildRefundApologyEmailCore(
        CommerceOrder order,
        long refundedAmountMinor,
        string feedbackToken,
        string portalBaseUrl,
        DateTime approvedAtUtc,
        CultureInfo culture,
        IStringLocalizer loc,
        string? configuredFromDisplayName)
    {
        var isRtl = culture.TextInfo.IsRightToLeft;
        var dir = isRtl ? "rtl" : "ltr";
        var textAlign = isRtl ? "right" : "left";
        var oppositeAlign = isRtl ? "left" : "right";
        var borderStart = isRtl ? "border-right" : "border-left";

        var cleanBase = string.IsNullOrWhiteSpace(portalBaseUrl)
            ? "https://licenses.anduinos.com"
            : portalBaseUrl.Trim().TrimEnd('/');
        var feedbackUrl = $"{cleanBase}/RefundFeedback/{Uri.EscapeDataString(feedbackToken)}";
        var amountFormatted = CurrencyFormatter.FormatMinorAmount(refundedAmountMinor, order.CurrencyCode);
        var approvedText = DateTime.SpecifyKind(approvedAtUtc, DateTimeKind.Utc)
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";

        var subject = loc["Your AnduinOS 2 Pro Refund Has Been Approved"].Value;
        var bannerBadge = loc["Refund Approved"].Value;
        var heading = loc["We are sorry to see you go"].Value;
        var lead = loc["Your full refund for AnduinOS 2 Pro has been approved. Depending on your bank or payment provider, the funds typically return to your original payment method within 3 to 10 business days."].Value;
        var summaryHeading = loc["Refund Summary"].Value;
        var productLabel = loc["Product"].Value;
        var amountLabel = loc["Refunded Amount"].Value;
        var txLabel = loc["Transaction ID"].Value;
        var approvedLabel = loc["Approved"].Value;
        var dataSafeTitle = loc["Your local files and encrypted disks remain untouched"].Value;
        var dataSafeBody = loc["Revoking a license only ends future official support and portal entitlements. Your computer, personal files, and any LUKS-encrypted drives will never be locked or disrupted."].Value;
        var feedbackTitle = loc["Help us improve AnduinOS (30 seconds, 100% anonymous)"].Value;
        var feedbackBody = loc["We are genuinely sorry that your experience fell short. If something frustrated you — activation, account setup, compatibility, or anything else — we would deeply appreciate hearing it directly. No sign-in is required, and your response is never linked to your order or email."].Value;
        var ctaLabel = loc["Share Anonymous Feedback"].Value;
        var linkValidityNote = loc["One-time private link · valid for 30 days · no promotional follow-ups."].Value;
        var fallbackIntro = loc["If the button does not work, open this link:"].Value;
        var refundProcessedBy = loc["Refund processed by"].Value;
        var productBy = loc["Product by"].Value;
        var termsLabel = loc["Terms"].Value;
        var privacyLabel = loc["Privacy"].Value;
        var refundPolicyLabel = loc["Refund Policy"].Value;
        var preheader = loc["Your full refund ({0}) has been approved. Your local files remain completely untouched.", amountFormatted].Value;

        var trimmedFrom = configuredFromDisplayName?.Trim();
        var fromDisplayName = string.IsNullOrEmpty(trimmedFrom) ||
                              string.Equals(trimmedFrom, "AnduinOS License Center", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(trimmedFrom, "AnduinOS Licensing Center", StringComparison.OrdinalIgnoreCase)
            ? loc["AnduinOS License Center"].Value
            : trimmedFrom;

        var text = new StringBuilder();
        text.AppendLine(heading);
        text.AppendLine();
        text.AppendLine(lead);
        text.AppendLine();
        text.AppendLine($"{summaryHeading}:");
        text.AppendLine($"  {productLabel}: AnduinOS 2 Pro × {order.Quantity}");
        text.AppendLine($"  {amountLabel}: {amountFormatted}");
        text.AppendLine($"  {txLabel}: {order.ProviderTransactionId}");
        text.AppendLine($"  {approvedLabel}: {approvedText}");
        text.AppendLine();
        text.AppendLine(dataSafeTitle);
        text.AppendLine(dataSafeBody);
        text.AppendLine();
        text.AppendLine(feedbackTitle);
        text.AppendLine(feedbackBody);
        text.AppendLine();
        text.AppendLine($"{ctaLabel}: {feedbackUrl}");
        text.AppendLine(linkValidityNote);
        text.AppendLine();
        text.AppendLine($"{refundProcessedBy} {order.SellerParty} | {productBy} {order.OurLegalEntity}");
        text.AppendLine($"{termsLabel}: https://www.anduinos.com/terms.html | {privacyLabel}: https://www.anduinos.com/privacy.html | {refundPolicyLabel}: https://www.anduinos.com/refund.html");

        var summaryRows = new StringBuilder();
        AppendSummaryRow(summaryRows, productLabel, $"AnduinOS 2 Pro &times; {order.Quantity}", textAlign, rawValue: true, forceLtr: true);
        AppendSummaryRow(summaryRows, amountLabel, amountFormatted, textAlign, forceLtr: true, bold: true);
        AppendSummaryRow(summaryRows, txLabel, order.ProviderTransactionId, textAlign, forceLtr: true, monospace: true);
        AppendSummaryRow(summaryRows, approvedLabel, approvedText, textAlign, forceLtr: true);

        var html = $$"""
            <!doctype html>
            <html lang="{{Encode(culture.Name)}}" dir="{{dir}}">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{Encode(subject)}}</title></head>
            <body dir="{{dir}}" style="margin:0;padding:0;background-color:#f1f5f9;color:#1e293b;text-align:{{textAlign}};font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,'PingFang SC','Hiragino Sans GB','Microsoft YaHei','Hiragino Kaku Gothic ProN','Yu Gothic','Malgun Gothic','Noto Sans Arabic',Arial,Helvetica,sans-serif;">
            <div style="display:none;max-height:0;overflow:hidden;opacity:0;mso-hide:all;">{{Encode(preheader)}}&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;</div>
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;">
            <tr><td align="center" style="padding:28px 12px;">
            <table role="presentation" width="600" bgcolor="#ffffff" cellspacing="0" cellpadding="0" dir="{{dir}}" style="width:100%;max-width:600px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;box-shadow:0 2px 8px rgba(15,23,42,0.05);text-align:{{textAlign}};">
              <tr>
                <td style="padding:20px 28px;background-color:#334155;border-radius:12px 12px 0 0;color:#ffffff;">
                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;border-collapse:collapse;">
                    <tr>
                      <td style="text-align:{{textAlign}};vertical-align:middle;padding-{{oppositeAlign}}:12px;font-size:18px;font-weight:700;line-height:1.25;letter-spacing:-0.01em;color:#ffffff;">
                        AnduinOS 2 Pro
                      </td>
                      <td style="text-align:{{oppositeAlign}};vertical-align:middle;white-space:nowrap;">
                        <span style="display:inline-block;padding:4px 10px;background-color:rgba(255,255,255,0.14);border:1px solid rgba(255,255,255,0.26);border-radius:999px;font-size:12px;font-weight:700;color:#ffffff;">{{Encode(bannerBadge)}}</span>
                      </td>
                    </tr>
                  </table>
                </td>
              </tr>
              <tr>
                <td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#1e293b;">
                  <h1 style="margin:0 0 10px;font-size:24px;line-height:1.3;color:#0f172a;">{{Encode(heading)}}</h1>
                  <p style="margin:0 0 22px;font-size:15px;line-height:1.65;color:#475569;">{{Encode(lead)}}</p>

                  <h2 style="margin:0 0 10px;font-size:13px;font-weight:700;letter-spacing:0.02em;color:#475569;">{{Encode(summaryHeading)}}</h2>
                  <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 20px;table-layout:fixed;border-collapse:collapse;font-size:13px;line-height:1.6;">
                    {{summaryRows}}
                  </table>

                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 22px;background-color:#f0fdfa;border:1px solid #99f6e4;{{borderStart}}:4px solid #0f766e;border-radius:8px;">
                    <tr>
                      <td style="padding:15px 18px;">
                        <div style="margin:0 0 5px;font-size:14px;font-weight:700;color:#115e59;">{{Encode(dataSafeTitle)}}</div>
                        <div style="font-size:13px;line-height:1.6;color:#134e4a;">{{Encode(dataSafeBody)}}</div>
                      </td>
                    </tr>
                  </table>

                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 18px;background-color:#f8fafc;border:1px solid #cbd5e1;{{borderStart}}:4px solid #334155;border-radius:10px;">
                    <tr>
                      <td style="padding:20px 22px;">
                        <div style="margin:0 0 8px;font-size:16px;font-weight:700;line-height:1.4;color:#0f172a;">{{Encode(feedbackTitle)}}</div>
                        <p style="margin:0 0 18px;font-size:14px;line-height:1.65;color:#475569;">{{Encode(feedbackBody)}}</p>
                        <div style="margin:0 0 12px;">
                          <a href="{{Encode(feedbackUrl)}}" style="display:inline-block;background-color:#1e293b;border:1px solid #1e293b;padding:12px 24px;color:#ffffff;text-decoration:none;font-size:14px;font-weight:700;line-height:1.25;border-radius:8px;">{{Encode(ctaLabel)}}</a>
                        </div>
                        <div style="font-size:12px;line-height:1.5;color:#64748b;">{{Encode(linkValidityNote)}}</div>
                      </td>
                    </tr>
                  </table>

                  <p style="margin:0;font-size:12px;line-height:1.6;color:#64748b;">
                    {{Encode(fallbackIntro)}}<br>
                    <a href="{{Encode(feedbackUrl)}}" dir="ltr" style="color:#334155;text-decoration:underline;overflow-wrap:anywhere;word-break:break-all;unicode-bidi:isolate;">{{Encode(feedbackUrl)}}</a>
                  </p>
                </td>
              </tr>
              <tr>
                <td style="padding:16px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;border-radius:0 0 12px 12px;font-size:12px;line-height:1.6;color:#64748b;">
                  {{Encode(refundProcessedBy)}} <strong style="color:#475569;">{{Encode(order.SellerParty)}}</strong> &middot; {{Encode(productBy)}} <strong style="color:#475569;">{{Encode(order.OurLegalEntity)}}</strong><br>
                  <a href="https://www.anduinos.com/terms.html" style="color:#334155;text-decoration:underline;">{{Encode(termsLabel)}}</a> &middot; <a href="https://www.anduinos.com/privacy.html" style="color:#334155;text-decoration:underline;">{{Encode(privacyLabel)}}</a> &middot; <a href="https://www.anduinos.com/refund.html" style="color:#334155;text-decoration:underline;">{{Encode(refundPolicyLabel)}}</a>
                </td>
              </tr>
            </table>
            </td></tr>
            </table>
            </body>
            </html>
            """;

        return new EmailMessagePayload(
            ToAddress: order.CustomerEmail!.Trim(),
            Subject: subject,
            TextBody: text.ToString(),
            HtmlBody: html,
            CultureName: culture.Name,
            FromDisplayName: fromDisplayName);
    }

    private static void AppendSummaryRow(
        StringBuilder html,
        string label,
        string value,
        string textAlign,
        bool rawValue = false,
        bool forceLtr = false,
        bool bold = false,
        bool monospace = false)
    {
        var encoded = rawValue ? value : Encode(value);
        var styleExtra = new StringBuilder();
        if (forceLtr)
        {
            styleExtra.Append("unicode-bidi:isolate;");
        }
        if (bold)
        {
            styleExtra.Append("font-weight:700;");
        }
        if (monospace)
        {
            styleExtra.Append("font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;");
        }

        var inner = styleExtra.Length > 0
            ? $"<span{(forceLtr ? " dir=\"ltr\"" : string.Empty)} style=\"{styleExtra}\">{encoded}</span>"
            : encoded;

        html.AppendLine("<tr>");
        html.AppendLine($"<th scope=\"row\" style=\"width:36%;padding:9px 12px;text-align:{textAlign};vertical-align:top;background-color:#f1f5f9;color:#334155;border:1px solid #e2e8f0;font-weight:600;overflow-wrap:anywhere;word-break:break-word;\">{Encode(label)}</th>");
        html.AppendLine($"<td style=\"padding:9px 12px;text-align:{textAlign};vertical-align:top;background-color:#ffffff;color:#0f172a;border:1px solid #e2e8f0;overflow-wrap:anywhere;word-break:break-word;\">{inner}</td>");
        html.AppendLine("</tr>");
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];
}
