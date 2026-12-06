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
        text.AppendLine("Invoices & Refunds: Manage your invoice or request a refund/statutory withdrawal via the Paddle buyer portal at https://paddle.net/");
        text.AppendLine("Terms of Service: https://www.anduinos.com/terms.html | Refund Policy: https://www.anduinos.com/refund.html");
        text.AppendLine($"Keep this email for your records. Manage devices or open support tickets anytime at {myLicensesUrl}");

        // HTML version
        var html = new StringBuilder();
        html.AppendLine("<!DOCTYPE html>");
        html.AppendLine("<html lang=\"en\"><body style=\"margin:0;padding:24px;background-color:#f4f6f9;font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,Helvetica,Arial,sans-serif;color:#1f2937;\">");
        html.AppendLine("<div style=\"max-width:600px;margin:0 auto;background:#ffffff;border-radius:12px;border:1px solid #e5e7eb;overflow:hidden;\">");

        if (isSandbox)
        {
            html.AppendLine("<div style=\"background:#fef3c7;color:#92400e;padding:12px 24px;font-size:13px;font-weight:600;border-bottom:1px solid #fcd34d;\">SANDBOX TEST ORDER — No real money was charged.</div>");
        }

        html.AppendLine("<div style=\"background:#111827;color:#ffffff;padding:24px;\">");
        html.AppendLine("<h1 style=\"margin:0;font-size:22px;font-weight:600;\">Your AnduinOS 2 Pro Activation Code</h1>");
        html.AppendLine("<p style=\"margin:8px 0 0;color:#9ca3af;font-size:14px;\">Thank you for supporting AnduinOS! Your license is ready to use immediately.</p>");
        html.AppendLine("</div>");

        html.AppendLine("<div style=\"padding:24px;\">");
        html.AppendLine("<p style=\"margin:0 0 12px;font-size:14px;color:#4b5563;\">" +
                        (formattedCodes.Count == 1
                            ? "Enter the activation code below during AnduinOS 2 Pro setup or inside <strong>aosver</strong>:"
                            : "Enter any of the activation codes below during AnduinOS 2 Pro setup or inside <strong>aosver</strong>:") +
                        "</p>");

        foreach (var code in formattedCodes)
        {
            html.AppendLine($"<div style=\"background:#f3f4f6;border:1px solid #d1d5db;border-radius:8px;padding:16px;margin:0 0 12px;text-align:center;font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,monospace;font-size:20px;font-weight:700;letter-spacing:1px;color:#111827;\">{WebUtility.HtmlEncode(code)}</div>");
        }

        html.AppendLine("<div style=\"background:#eff6ff;border:1px solid #bfdbfe;border-radius:8px;padding:14px 16px;margin:16px 0;font-size:13px;color:#1e3a8a;\">");
        if (isBound)
        {
            html.AppendLine($"<strong>Linked to your Aiursoft account:</strong> This code is already saved in <a href=\"{WebUtility.HtmlEncode(myLicensesUrl)}\" style=\"color:#1d4ed8;\">My Devices &amp; Licenses</a> where you can manage your 7 active devices and open official support tickets.");
        }
        else
        {
            html.AppendLine($"<strong>No account required to activate:</strong> You can install and activate AnduinOS 2 Pro offline forever without registering. If you later want to manage your 7 active devices or submit official support tickets, sign in at <a href=\"{WebUtility.HtmlEncode(myLicensesUrl)}\" style=\"color:#1d4ed8;\">licenses.anduinos.com/MyLicenses</a> and click <strong>Redeem Activation Code</strong>.");
        }

        html.AppendLine("</div>");

        html.AppendLine("<h2 style=\"margin:20px 0 8px;font-size:15px;font-weight:600;color:#111827;\">Order Summary</h2>");
        html.AppendLine("<table style=\"width:100%;border-collapse:collapse;font-size:13px;color:#374151;\">");
        AppendRow(html, "Product", $"AnduinOS 2 Pro &times; {order.Quantity}", rawValue: true);
        AppendRow(html, "Amount Paid", amountFormatted);
        AppendRow(html, "Paddle Transaction ID", order.ProviderTransactionId);
        if (!string.IsNullOrWhiteSpace(order.ProviderInvoiceNumber))
        {
            AppendRow(html, "Invoice Number", order.ProviderInvoiceNumber);
        }

        AppendRow(html, "Official Support Through", supportExpiryText);
        AppendRow(html, "Merchant of Record", order.SellerParty);
        AppendRow(html, "Product Supplier", order.OurLegalEntity);
        html.AppendLine("</table>");

        html.AppendLine("<p style=\"margin:20px 0 8px;font-size:12px;color:#6b7280;\">Please keep this email in a safe place. Once activated online, AnduinOS 2 Pro continues working permanently even offline. Your files and encrypted disks always remain yours.</p>");
        html.AppendLine("<p style=\"margin:0;font-size:12px;color:#6b7280;\">Manage invoices or refund/withdrawal requests via <a href=\"https://paddle.net/\" style=\"color:#2563eb;\">paddle.net</a> &middot; <a href=\"https://www.anduinos.com/terms.html\" style=\"color:#2563eb;\">Terms of Service</a> &middot; <a href=\"https://www.anduinos.com/refund.html\" style=\"color:#2563eb;\">Refund Policy</a></p>");
        html.AppendLine("</div>");
        html.AppendLine("</div>");
        html.AppendLine("</body></html>");

        return new EmailMessagePayload(
            ToAddress: order.CustomerEmail!.Trim(),
            Subject: subject,
            TextBody: text.ToString(),
            HtmlBody: html.ToString());
    }

    private static void AppendRow(StringBuilder html, string label, string value, bool rawValue = false)
    {
        var encodedValue = rawValue ? value : WebUtility.HtmlEncode(value);
        html.AppendLine("<tr>");
        html.AppendLine($"<td style=\"padding:6px 0;color:#6b7280;border-bottom:1px solid #f3f4f6;\">{WebUtility.HtmlEncode(label)}</td>");
        html.AppendLine($"<td style=\"padding:6px 0;text-align:right;font-weight:500;border-bottom:1px solid #f3f4f6;\">{encodedValue}</td>");
        html.AppendLine("</tr>");
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }
}
