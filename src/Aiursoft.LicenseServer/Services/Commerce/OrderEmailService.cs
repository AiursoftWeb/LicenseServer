using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.LicenseServer.Services.Commerce;

public sealed record EmailMessagePayload(
    string ToAddress,
    string Subject,
    string TextBody,
    string HtmlBody);

public interface ISmtpEmailTransport
{
    Task SendAsync(SmtpSettings settings, EmailMessagePayload payload, CancellationToken cancellationToken = default);
}

public sealed class SmtpEmailTransport : ISmtpEmailTransport, IScopedDependency
{
    public async Task SendAsync(SmtpSettings settings, EmailMessagePayload payload, CancellationToken cancellationToken = default)
    {
        using var message = new MailMessage();
        message.From = new MailAddress(settings.FromAddress, settings.FromDisplayName, Encoding.UTF8);
        message.To.Add(new MailAddress(payload.ToAddress));
        message.Subject = payload.Subject;
        message.SubjectEncoding = Encoding.UTF8;
        message.Body = payload.TextBody;
        message.BodyEncoding = Encoding.UTF8;
        message.IsBodyHtml = false;

        var htmlView = AlternateView.CreateAlternateViewFromString(
            payload.HtmlBody,
            Encoding.UTF8,
            MediaTypeNames.Text.Html);
        message.AlternateViews.Add(htmlView);

        using var client = new SmtpClient(settings.Host, settings.Port);
        client.EnableSsl = settings.EnableSsl;
        client.DeliveryMethod = SmtpDeliveryMethod.Network;
        client.Timeout = 10_000;

        if (!string.IsNullOrWhiteSpace(settings.Username))
        {
            client.UseDefaultCredentials = false;
            client.Credentials = new NetworkCredential(settings.Username, settings.Password);
        }

        // SmtpClient.Timeout is ignored by SendMailAsync; enforce a real deadline via linked CancellationToken.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
        await client.SendMailAsync(message, timeoutCts.Token);
    }
}

public sealed record OrderEmailSendResult(bool Sent, string? ErrorMessage);

public class OrderEmailService(
    ISmtpSettingsProvider smtpSettingsProvider,
    ISmtpEmailTransport emailTransport,
    GlobalSettingsService globalSettings,
    ILogger<OrderEmailService> logger) : IScopedDependency
{
    public async Task<OrderEmailSendResult> TrySendOrderFulfillmentEmailAsync(
        CommerceOrder order,
        IReadOnlyList<LicenseCode> codes,
        CancellationToken cancellationToken = default)
    {
        var recipient = order.CustomerEmail?.Trim();
        if (string.IsNullOrWhiteSpace(recipient))
        {
            const string msg = "Order has no customer email address on record.";
            order.DeliveryEmailError = msg;
            return new OrderEmailSendResult(false, msg);
        }

        var activeCodes = codes
            .Where(c => c.Status == LicenseCodeStatus.Issued)
            .OrderBy(c => c.Id)
            .ToList();
        if (activeCodes.Count == 0)
        {
            const string msg = "No active issued license codes are attached to this order.";
            order.DeliveryEmailError = msg;
            return new OrderEmailSendResult(false, msg);
        }

        var smtp = await smtpSettingsProvider.GetAsync();
        if (!smtp.IsConfigured)
        {
            const string msg = "SMTP email delivery is not enabled or configured.";
            order.DeliveryEmailError = msg;
            logger.LogInformation(
                "Skipping fulfillment email for CommerceOrder #{OrderId} ({TransactionId}): {Reason}",
                order.Id, order.ProviderTransactionId, msg);
            return new OrderEmailSendResult(false, msg);
        }

        var portalBaseUrl = (await globalSettings.GetSettingValueAsync(SettingsMap.AlertCenterPublicBaseUrl))
            .Trim()
            .TrimEnd('/');
        if (string.IsNullOrWhiteSpace(portalBaseUrl))
        {
            portalBaseUrl = "https://licenses.anduinos.com";
        }

        var payload = BuildFulfillmentEmail(order, activeCodes, portalBaseUrl);

        try
        {
            await emailTransport.SendAsync(smtp, payload, cancellationToken);
            order.DeliveryEmailSentAtUtc = DateTime.UtcNow;
            order.DeliveryEmailError = null;
            logger.LogInformation(
                "Sent AnduinOS 2 Pro fulfillment email for CommerceOrder #{OrderId} ({TransactionId}) to {Recipient}.",
                order.Id, order.ProviderTransactionId, recipient);
            return new OrderEmailSendResult(true, null);
        }
        catch (Exception ex)
        {
            var err = Truncate($"SMTP delivery failed: {ex.Message}", 500);
            order.DeliveryEmailError = err;
            logger.LogWarning(
                ex,
                "Failed to send fulfillment email for CommerceOrder #{OrderId} ({TransactionId}) to {Recipient}.",
                order.Id, order.ProviderTransactionId, recipient);
            return new OrderEmailSendResult(false, err);
        }
    }

    public static EmailMessagePayload BuildFulfillmentEmail(
        CommerceOrder order,
        IReadOnlyList<LicenseCode> activeCodes,
        string portalBaseUrl)
    {
        var isSandbox = order.Environment == CommerceEnvironment.Sandbox;
        var subjectPrefix = isSandbox ? "[Sandbox Test] " : string.Empty;
        var subject = $"{subjectPrefix}Your AnduinOS 2 Pro Activation Code";

        var formattedCodes = activeCodes
            .Select(c => LicenseCodeFormatter.FormatDisplay(c.Code))
            .ToList();
        var amountFormatted = CurrencyFormatter.FormatMinorAmount(order.TotalMinor, order.CurrencyCode);
        var supportExpiry = activeCodes
            .Where(c => c.SupportExpiresAtUtc.HasValue)
            .Select(c => c.SupportExpiresAtUtc!.Value)
            .OrderByDescending(d => d)
            .FirstOrDefault();
        var supportExpiryText = supportExpiry != default
            ? supportExpiry.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " UTC"
            : "1 year from purchase";
        var isBound = !string.IsNullOrWhiteSpace(order.UserId);
        var myLicensesUrl = $"{portalBaseUrl}/MyLicenses";
        var certificatePortalUrl = isBound ? myLicensesUrl : $"{myLicensesUrl}?redeem=true";
        const string docsUrl = "https://docs.anduinos.com";

        // Plain-text version
        var text = new StringBuilder();
        if (isSandbox)
        {
            text.AppendLine("[SANDBOX TEST ORDER — No real money was charged]");
            text.AppendLine();
        }

        text.AppendLine(formattedCodes.Count == 1
            ? "Your AnduinOS 2 Pro activation code:"
            : "Your AnduinOS 2 Pro activation codes:");
        foreach (var code in formattedCodes)
        {
            text.AppendLine($"  {code}");
        }

        text.AppendLine();
        text.AppendLine("Enter this code during setup or in AnduinOS's built-in activation tool. Covers up to 7 active PCs for one individual user on the AnduinOS 2.x series.");
        text.AppendLine();
        text.AppendLine($"Installation Guide: {docsUrl}");
        text.AppendLine($"Manage Devices & Support: {myLicensesUrl}");
        text.AppendLine($"Printable Certificate of Authenticity: {certificatePortalUrl}");
        if (isBound)
        {
            text.AppendLine("Account: Linked to your Aiursoft account.");
        }

        text.AppendLine();
        text.AppendLine("Order Summary:");
        text.AppendLine($"  Product: AnduinOS 2 Pro x{order.Quantity}");
        text.AppendLine($"  Amount Paid: {amountFormatted}");
        text.AppendLine($"  Transaction ID: {order.ProviderTransactionId}");
        if (!string.IsNullOrWhiteSpace(order.ProviderInvoiceNumber))
        {
            text.AppendLine($"  Invoice: {order.ProviderInvoiceNumber}");
        }

        text.AppendLine($"  Support Until: {supportExpiryText}");
        text.AppendLine($"  Merchant of Record: {order.SellerParty}");
        text.AppendLine($"  Supplier: {order.OurLegalEntity}");
        text.AppendLine();
        text.AppendLine("Keep this email for your records.");
        text.AppendLine("Invoices & refunds: https://paddle.net/ | Terms: https://www.anduinos.com/terms.html | Privacy: https://www.anduinos.com/privacy.html | Refund Policy: https://www.anduinos.com/refund.html");

        // HTML version (table-based, minimal & scannable, aligned with AlertCenter & DMS)
        var headerBg = isSandbox ? "#f7c948" : "#175cd3";
        var headerFg = isSandbox ? "#382600" : "#ffffff";
        var headerTitle = isSandbox
            ? "AnduinOS 2 Pro &middot; Sandbox Test"
            : "AnduinOS 2 Pro";
        var headingText = formattedCodes.Count == 1
            ? "Your activation code"
            : "Your activation codes";

        var codeRows = new StringBuilder();
        for (var i = 0; i < formattedCodes.Count; i++)
        {
            var topPadding = i == 0 ? "0" : "10px";
            codeRows.AppendLine(
                $"<div style=\"padding-top:{topPadding};font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;font-size:22px;font-weight:700;letter-spacing:2px;color:#0f172a;overflow-wrap:anywhere;word-break:break-word;\">{Encode(formattedCodes[i])}</div>");
        }

        var sandboxNoticeHtml = isSandbox
            ? "<p style=\"margin:0 0 18px;padding:10px 14px;background-color:#fffbeb;border:1px solid #fcd34d;border-radius:6px;font-size:13px;line-height:1.5;color:#92400e;\"><strong>SANDBOX TEST ORDER</strong> &mdash; No real money was charged.</p>"
            : string.Empty;

        var summaryRows = new StringBuilder();
        AppendSummaryRow(summaryRows, "Product", $"AnduinOS 2 Pro &times; {order.Quantity}", rawValue: true);
        AppendSummaryRow(summaryRows, "Amount Paid", amountFormatted);
        AppendSummaryRow(summaryRows, "Transaction ID", order.ProviderTransactionId);
        if (!string.IsNullOrWhiteSpace(order.ProviderInvoiceNumber))
        {
            AppendSummaryRow(summaryRows, "Invoice", order.ProviderInvoiceNumber);
        }

        AppendSummaryRow(summaryRows, "Support Until", supportExpiryText);
        if (isBound)
        {
            AppendSummaryRow(summaryRows, "Account", "Linked to your Aiursoft account");
        }

        AppendSummaryRow(summaryRows, "Merchant of Record", order.SellerParty);
        AppendSummaryRow(summaryRows, "Supplier", order.OurLegalEntity);

        var html = $$"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0;padding:0;background-color:#f1f5f9;color:#172b4d;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Arial,Helvetica,sans-serif;">
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;">
            <tr><td align="center" style="padding:24px 12px;">
            <table role="presentation" width="600" bgcolor="#ffffff" cellspacing="0" cellpadding="0" style="width:100%;max-width:600px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;">
              <tr>
                <td style="padding:18px 28px;background-color:{{headerBg}};border-radius:12px 12px 0 0;color:{{headerFg}};font-size:18px;font-weight:bold;letter-spacing:-0.01em;">
                  {{headerTitle}}
                </td>
              </tr>
              <tr>
                <td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#172b4d;">
                  <h1 style="margin:0 0 8px;font-size:24px;line-height:1.3;color:#102a43;">{{headingText}}</h1>
                  <p style="margin:0 0 20px;font-size:15px;line-height:1.6;color:#526579;">Enter this code during setup or in <strong>AnduinOS's built-in activation tool</strong>. Covers up to 7 active PCs for one individual user on the AnduinOS 2.x series.</p>
                  {{sandboxNoticeHtml}}
                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 22px;background-color:#f8fafc;border:1px solid #cbd5e1;border-left:4px solid #175cd3;border-radius:8px;">
                    <tr>
                      <td style="padding:18px 20px;">
                        {{codeRows}}
                      </td>
                    </tr>
                  </table>
                  <table role="presentation" cellspacing="0" cellpadding="0" style="margin:0 0 26px;">
                    <tr>
                      <td bgcolor="#175cd3" style="border-radius:6px;">
                        <a href="{{Encode(docsUrl)}}" style="display:inline-block;border:1px solid #175cd3;padding:11px 20px;color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;border-radius:6px;">Installation Guide</a>
                      </td>
                      <td style="padding-left:12px;">
                        <a href="{{Encode(myLicensesUrl)}}" style="display:inline-block;border:1px solid #cbd5e1;padding:11px 18px;color:#334155;background-color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;border-radius:6px;">Manage Devices &amp; Support</a>
                      </td>
                    </tr>
                  </table>
                  <p style="margin:0 0 22px;font-size:13px;line-height:1.55;color:#526579;">
                    Want to print your official <strong>Certificate of Authenticity</strong> &amp; 70&times;21mm case label? <a href="{{Encode(certificatePortalUrl)}}" style="color:#175cd3;text-decoration:underline;">Open your license portal</a> to view or print anytime.
                  </p>
                  <h2 style="margin:0 0 10px;font-size:14px;line-height:1.5;color:#102a43;">Order Summary</h2>
                  <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;table-layout:fixed;border-collapse:collapse;font-size:13px;line-height:1.6;">
                    {{summaryRows}}
                  </table>
                </td>
              </tr>
              <tr>
                <td style="padding:16px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;border-radius:0 0 12px 12px;font-size:12px;line-height:1.6;color:#526579;">
                  Keep this email for your records. Invoices &amp; refunds: <a href="https://paddle.net/" style="color:#175cd3;text-decoration:underline;">paddle.net</a> &middot; <a href="https://www.anduinos.com/terms.html" style="color:#175cd3;text-decoration:underline;">Terms</a> &middot; <a href="https://www.anduinos.com/privacy.html" style="color:#175cd3;text-decoration:underline;">Privacy</a> &middot; <a href="https://www.anduinos.com/refund.html" style="color:#175cd3;text-decoration:underline;">Refund Policy</a>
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
            HtmlBody: html);
    }

    private static void AppendSummaryRow(StringBuilder html, string label, string value, bool rawValue = false)
    {
        var encodedValue = rawValue ? value : Encode(value);
        html.AppendLine("<tr>");
        html.AppendLine($"<th scope=\"row\" style=\"width:36%;padding:9px 12px;text-align:left;vertical-align:top;background-color:#f1f5f9;color:#334155;border:1px solid #e2e8f0;font-weight:600;overflow-wrap:anywhere;word-break:break-word;\">{Encode(label)}</th>");
        html.AppendLine($"<td style=\"padding:9px 12px;vertical-align:top;background-color:#ffffff;color:#102a43;border:1px solid #e2e8f0;overflow-wrap:anywhere;word-break:break-word;\">{encodedValue}</td>");
        html.AppendLine("</tr>");
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
