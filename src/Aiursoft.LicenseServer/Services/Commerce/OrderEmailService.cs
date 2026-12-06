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
        message.BodyEncoding = Encoding.UTF8;

        var plainView = AlternateView.CreateAlternateViewFromString(
            payload.TextBody,
            Encoding.UTF8,
            MediaTypeNames.Text.Plain);
        var htmlView = AlternateView.CreateAlternateViewFromString(
            payload.HtmlBody,
            Encoding.UTF8,
            MediaTypeNames.Text.Html);
        message.AlternateViews.Add(plainView);
        message.AlternateViews.Add(htmlView);

        using var client = new SmtpClient(settings.Host, settings.Port);
        client.EnableSsl = settings.EnableSsl;
        client.DeliveryMethod = SmtpDeliveryMethod.Network;
        client.Timeout = 15000;

        if (!string.IsNullOrWhiteSpace(settings.Username))
        {
            client.UseDefaultCredentials = false;
            client.Credentials = new NetworkCredential(settings.Username, settings.Password);
        }

        await client.SendMailAsync(message, cancellationToken);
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
            : "1 year from purchase date";
        var myLicensesUrl = $"{portalBaseUrl}/MyLicenses";
        const string docsUrl = "https://docs.anduinos.com";
        var isBound = !string.IsNullOrWhiteSpace(order.UserId);

        // Plain-text version
        var text = new StringBuilder();
        if (isSandbox)
        {
            text.AppendLine("*** SANDBOX TEST ORDER — NO REAL MONEY WAS CHARGED ***");
            text.AppendLine();
        }

        text.AppendLine("Thank you for purchasing AnduinOS 2 Pro!");
        text.AppendLine();
        text.AppendLine(formattedCodes.Count == 1
            ? "Your activation code:"
            : "Your activation codes:");
        foreach (var code in formattedCodes)
        {
            text.AppendLine($"  {code}");
        }

        text.AppendLine();
        text.AppendLine("How to activate (no Aiursoft account required):");
        text.AppendLine("1. During AnduinOS 2 Pro installation—or anytime inside aosver (About / Activation)—enter your 20-character activation code.");
        text.AppendLine("2. Once activated online, your PC stays activated permanently, even completely offline.");
        text.AppendLine("3. Each license covers up to 7 active computers on AnduinOS 2.x.");
        text.AppendLine();

        if (isBound)
        {
            text.AppendLine($"Account link: This license is already linked to your Aiursoft account. Manage devices or open official support tickets at {myLicensesUrl}");
        }
        else
        {
            text.AppendLine("Optional account binding:");
            text.AppendLine($"You do NOT need an Aiursoft account to install or activate AnduinOS 2 Pro. Whenever you want to view/remove your 7 active devices or submit official support tickets, sign in at {myLicensesUrl} and click \"Redeem Activation Code\".");
        }

        text.AppendLine();
        text.AppendLine("Order Summary:");
        text.AppendLine($"  Product: AnduinOS 2 Pro (x{order.Quantity})");
        text.AppendLine($"  Amount Paid: {amountFormatted}");
        text.AppendLine($"  Paddle Transaction ID: {order.ProviderTransactionId}");
        if (!string.IsNullOrWhiteSpace(order.ProviderInvoiceNumber))
        {
            text.AppendLine($"  Invoice Number: {order.ProviderInvoiceNumber}");
        }

        text.AppendLine($"  Official Support Through: {supportExpiryText}");
        text.AppendLine($"  Merchant of Record: {order.SellerParty}");
        text.AppendLine($"  Product Supplier: {order.OurLegalEntity}");
        text.AppendLine();
        text.AppendLine($"Installation Guide: {docsUrl}");
        text.AppendLine("Invoices & Refunds: Manage your invoice or request a refund/statutory withdrawal via the Paddle buyer portal at https://paddle.net/");
        text.AppendLine("Terms of Service: https://www.anduinos.com/terms.html | Refund Policy: https://www.anduinos.com/refund.html");
        text.AppendLine($"Keep this email for your records. Manage devices or open support tickets anytime at {myLicensesUrl}");

        // HTML version (table-based, email-client-proof design consistent with AlertCenter & DMS)
        var headerBg = isSandbox ? "#f7c948" : "#175cd3";
        var headerFg = isSandbox ? "#382600" : "#ffffff";
        var headerTitle = isSandbox
            ? "AnduinOS 2 Pro &middot; Sandbox Test Order"
            : "AnduinOS 2 Pro &middot; License Issued";
        var badgeBg = isSandbox ? "#fff3d6" : "#e7f4eb";
        var badgeFg = isSandbox ? "#92400e" : "#15803d";
        var badgeText = isSandbox ? "SANDBOX TEST &middot; NO CHARGE" : "PRO LICENSE &middot; LIFETIME OFFLINE";
        var codeLabel = formattedCodes.Count == 1 ? "ACTIVATION CODE" : "ACTIVATION CODES";
        var primaryCtaLabel = isBound ? "Manage Devices &amp; Support" : "Manage Devices / Redeem Code";

        var codeRows = new StringBuilder();
        for (var i = 0; i < formattedCodes.Count; i++)
        {
            var topPadding = i == 0 ? "6px" : "10px";
            codeRows.AppendLine(
                $"<div style=\"padding-top:{topPadding};font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;font-size:22px;font-weight:700;letter-spacing:2px;color:#0f172a;overflow-wrap:anywhere;word-break:break-word;\">{Encode(formattedCodes[i])}</div>");
        }

        var sandboxNoticeHtml = isSandbox
            ? "<p style=\"margin:0 0 18px;padding:10px 14px;background-color:#fffbeb;border:1px solid #fcd34d;border-radius:6px;font-size:13px;line-height:1.5;color:#92400e;\"><strong>SANDBOX TEST ORDER</strong> &mdash; No real money was charged.</p>"
            : string.Empty;

        var accountGuidanceHtml = isBound
            ? $"<strong>Linked to your Aiursoft account:</strong> This code is already saved in <a href=\"{Encode(myLicensesUrl)}\" style=\"color:#175cd3;text-decoration:underline;\">My Devices &amp; Licenses</a>, where you can manage your 7 active computers and open official support tickets."
            : $"<strong>No account required to activate:</strong> Install and activate AnduinOS 2 Pro offline forever without registering. Whenever you want to manage your 7 active computers or submit official support tickets, sign in at <a href=\"{Encode(myLicensesUrl)}\" style=\"color:#175cd3;text-decoration:underline;\">licenses.anduinos.com/MyLicenses</a> and click <strong>Redeem Activation Code</strong>.";

        var summaryRows = new StringBuilder();
        AppendSummaryRow(summaryRows, "Product", $"AnduinOS 2 Pro &times; {order.Quantity}", rawValue: true);
        AppendSummaryRow(summaryRows, "Amount Paid", amountFormatted);
        AppendSummaryRow(summaryRows, "Paddle Transaction ID", order.ProviderTransactionId);
        if (!string.IsNullOrWhiteSpace(order.ProviderInvoiceNumber))
        {
            AppendSummaryRow(summaryRows, "Invoice Number", order.ProviderInvoiceNumber);
        }

        AppendSummaryRow(summaryRows, "Official Support Through", supportExpiryText);
        AppendSummaryRow(summaryRows, "Merchant of Record", order.SellerParty);
        AppendSummaryRow(summaryRows, "Product Supplier", order.OurLegalEntity);

        var html = $$"""
            <!doctype html>
            <html lang="en">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0;padding:0;background-color:#f1f5f9;color:#172b4d;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Arial,Helvetica,sans-serif;">
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;">
            <tr><td align="center" style="padding:24px 12px;">
            <table role="presentation" width="640" bgcolor="#ffffff" cellspacing="0" cellpadding="0" style="width:100%;max-width:640px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;">
              <tr>
                <td style="padding:20px 28px;background-color:{{headerBg}};border-radius:12px 12px 0 0;color:{{headerFg}};font-size:19px;font-weight:bold;letter-spacing:-0.01em;">
                  {{headerTitle}}
                </td>
              </tr>
              <tr>
                <td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#172b4d;">
                  <span style="display:inline-block;padding:5px 11px;background-color:{{badgeBg}};border-radius:6px;color:{{badgeFg}};font-size:12px;font-weight:bold;letter-spacing:0.03em;">{{badgeText}}</span>
                  <h1 style="margin:16px 0 10px;font-size:24px;line-height:1.35;color:#102a43;">Your AnduinOS 2 Pro Activation Code</h1>
                  <p style="margin:0 0 20px;font-size:15px;line-height:1.6;color:#526579;">Thank you for supporting AnduinOS. Enter your code during AnduinOS 2 Pro setup or inside <strong>aosver</strong> &mdash; once activated online, your PC stays activated permanently even completely offline.</p>
                  {{sandboxNoticeHtml}}
                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 22px;background-color:#f8fafc;border:1px solid #cbd5e1;border-left:4px solid #175cd3;border-radius:8px;">
                    <tr>
                      <td style="padding:18px 20px;">
                        <div style="font-size:11px;font-weight:bold;letter-spacing:0.08em;color:#526579;">{{codeLabel}}</div>
                        {{codeRows}}
                      </td>
                    </tr>
                  </table>
                  <table role="presentation" cellspacing="0" cellpadding="0" style="margin:0 0 22px;">
                    <tr>
                      <td bgcolor="#175cd3" style="border-radius:6px;">
                        <a href="{{Encode(myLicensesUrl)}}" style="display:inline-block;border:1px solid #175cd3;padding:12px 20px;color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;border-radius:6px;">{{primaryCtaLabel}}</a>
                      </td>
                      <td style="padding-left:12px;">
                        <a href="{{Encode(docsUrl)}}" style="display:inline-block;border:1px solid #cbd5e1;padding:12px 18px;color:#334155;background-color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;border-radius:6px;">Installation Guide</a>
                      </td>
                    </tr>
                  </table>
                  <div style="padding:15px 18px;background-color:#f8fafc;border:1px solid #e2e8f0;border-radius:8px;font-size:13px;line-height:1.65;color:#334155;">
                    {{accountGuidanceHtml}}
                  </div>
                  <h2 style="margin:26px 0 10px;font-size:14px;line-height:1.5;color:#102a43;">Order Summary</h2>
                  <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;table-layout:fixed;border-collapse:collapse;font-size:13px;line-height:1.6;">
                    {{summaryRows}}
                  </table>
                  <p style="margin:22px 0 0;font-size:12px;line-height:1.6;color:#526579;">If the button does not work, open this link:<br>
                    <a href="{{Encode(myLicensesUrl)}}" style="color:#175cd3;overflow-wrap:anywhere;word-break:break-all;">{{Encode(myLicensesUrl)}}</a>
                  </p>
                </td>
              </tr>
              <tr>
                <td style="padding:18px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;border-radius:0 0 12px 12px;font-size:12px;line-height:1.7;color:#526579;">
                  <p style="margin:0 0 6px;">Keep this email in a safe place. Each license covers up to 7 active computers on AnduinOS 2.x with zero telemetry and zero desktop watermarks.</p>
                  <p style="margin:0;">Invoices &amp; refunds via <a href="https://paddle.net/" style="color:#175cd3;text-decoration:underline;">paddle.net</a> &middot; <a href="https://www.anduinos.com/terms.html" style="color:#175cd3;text-decoration:underline;">Terms of Service</a> &middot; <a href="https://www.anduinos.com/refund.html" style="color:#175cd3;text-decoration:underline;">Refund Policy</a></p>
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
        html.AppendLine($"<th scope=\"row\" style=\"width:38%;padding:10px 12px;text-align:left;vertical-align:top;background-color:#f1f5f9;color:#334155;border:1px solid #e2e8f0;font-weight:600;overflow-wrap:anywhere;word-break:break-word;\">{Encode(label)}</th>");
        html.AppendLine($"<td style=\"padding:10px 12px;vertical-align:top;background-color:#ffffff;color:#102a43;border:1px solid #e2e8f0;overflow-wrap:anywhere;word-break:break-word;\">{encodedValue}</td>");
        html.AppendLine("</tr>");
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
