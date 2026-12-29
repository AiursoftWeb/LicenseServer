using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.Scanner.Abstractions;
using Aiursoft.WebTools.OfficialPlugins;
using Microsoft.Extensions.Localization;

namespace Aiursoft.LicenseServer.Services.Commerce;

public sealed record EmailMessagePayload(
    string ToAddress,
    string Subject,
    string TextBody,
    string HtmlBody,
    string CultureName = "en-US",
    string? FromDisplayName = null,
    string? MessageId = null,
    string? InReplyTo = null,
    string? References = null);

public interface ISmtpEmailTransport
{
    Task SendAsync(SmtpSettings settings, EmailMessagePayload payload, CancellationToken cancellationToken = default);
}

public sealed class SmtpEmailTransport : ISmtpEmailTransport, IScopedDependency
{
    public async Task SendAsync(SmtpSettings settings, EmailMessagePayload payload, CancellationToken cancellationToken = default)
    {
        using var message = new MailMessage();
        var effectiveDisplayName = string.IsNullOrWhiteSpace(payload.FromDisplayName)
            ? settings.FromDisplayName
            : payload.FromDisplayName;
        message.From = new MailAddress(settings.FromAddress, effectiveDisplayName, Encoding.UTF8);
        message.To.Add(new MailAddress(payload.ToAddress));
        message.Subject = payload.Subject;
        message.SubjectEncoding = Encoding.UTF8;
        message.HeadersEncoding = Encoding.UTF8;
        message.Body = payload.TextBody;
        message.BodyEncoding = Encoding.UTF8;
        message.IsBodyHtml = false;
        if (!string.IsNullOrWhiteSpace(payload.CultureName))
        {
            message.Headers.Add("Content-Language", payload.CultureName);
        }

        if (!string.IsNullOrWhiteSpace(payload.MessageId))
        {
            message.Headers.Add("Message-ID", payload.MessageId);
        }

        if (!string.IsNullOrWhiteSpace(payload.InReplyTo))
        {
            message.Headers.Add("In-Reply-To", payload.InReplyTo);
        }

        if (!string.IsNullOrWhiteSpace(payload.References))
        {
            message.Headers.Add("References", payload.References);
        }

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

public partial class OrderEmailService(
    ISmtpSettingsProvider smtpSettingsProvider,
    ISmtpEmailTransport emailTransport,
    GlobalSettingsService globalSettings,
    IStringLocalizer<OrderEmailService> localizer,
    ILogger<OrderEmailService> logger) : IScopedDependency
{
    private sealed class PassthroughLocalizer : IStringLocalizer
    {
        public static readonly PassthroughLocalizer Instance = new();

        public LocalizedString this[string name] => new(name, name, resourceNotFound: false);

        public LocalizedString this[string name, params object[] arguments] =>
            new(name, string.Format(CultureInfo.CurrentUICulture, name, arguments), resourceNotFound: false);

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => [];
    }

    public static string? NormalizeLocale(string? rawLocale)
    {
        if (string.IsNullOrWhiteSpace(rawLocale))
        {
            return null;
        }

        var normalized = rawLocale.Trim().Replace('_', '-');
        if (normalized.Length > 16 || !LocaleTagRegex().IsMatch(normalized))
        {
            return null;
        }

        var supportedKeys = LocalizationPlugin.SupportedCultures.Keys;
        foreach (var key in supportedKeys)
        {
            if (string.Equals(key, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        var segments = normalized.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        var lang = segments[0].ToLowerInvariant();
        if (lang == "zh")
        {
            var isTraditional = segments.Skip(1).Any(s =>
                s.Equals("hant", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("tw", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("mo", StringComparison.OrdinalIgnoreCase));
            var isHongKong = segments.Skip(1).Any(s => s.Equals("hk", StringComparison.OrdinalIgnoreCase));
            if (isHongKong)
            {
                return "zh-HK";
            }

            return isTraditional ? "zh-TW" : "zh-CN";
        }

        if (lang == "pt")
        {
            var isBrazil = segments.Skip(1).Any(s => s.Equals("br", StringComparison.OrdinalIgnoreCase));
            return isBrazil ? "pt-BR" : "pt-PT";
        }

        if (lang == "en")
        {
            var isGb = segments.Skip(1).Any(s => s.Equals("gb", StringComparison.OrdinalIgnoreCase));
            return isGb ? "en-GB" : "en-US";
        }

        foreach (var key in supportedKeys)
        {
            if (key.StartsWith(lang + "-", StringComparison.OrdinalIgnoreCase))
            {
                return key;
            }
        }

        return null;
    }

    public static CultureInfo ResolveEmailCulture(string? customerLocale)
    {
        var normalized = NormalizeLocale(customerLocale) ?? "en-US";
        return CultureInfo.GetCultureInfo(normalized);
    }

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

        string? generatedEmailClaimToken = null;
        if (string.IsNullOrWhiteSpace(order.UserId) && order.Id > 0)
        {
            generatedEmailClaimToken = RandomNumberGenerator.GetHexString(64, lowercase: true);
        }

        var payload = BuildFulfillmentEmail(
            order,
            activeCodes,
            portalBaseUrl,
            localizer,
            smtp.FromDisplayName,
            generatedEmailClaimToken);

        try
        {
            await emailTransport.SendAsync(smtp, payload, cancellationToken);
            order.DeliveryEmailSentAtUtc = DateTime.UtcNow;
            order.DeliveryEmailError = null;
            if (!string.IsNullOrWhiteSpace(generatedEmailClaimToken))
            {
                order.EmailClaimTokenHash = PaddleWebhookService.ComputeClaimTokenHash(generatedEmailClaimToken);
            }
            logger.LogInformation(
                "Sent AnduinOS 2 Pro fulfillment email for CommerceOrder #{OrderId} ({TransactionId}) to {Recipient} (locale={Locale}).",
                order.Id, order.ProviderTransactionId, recipient, NormalizeLocale(order.CustomerLocale) ?? "en-US");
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

    public async Task<OrderEmailSendResult> TrySendOrderClaimOtpEmailAsync(
        string recipientEmail,
        string otpCode,
        string productEdition,
        DateTime orderCreatedAtUtc,
        string? customerLocale,
        bool isSandbox,
        CancellationToken cancellationToken = default)
    {
        var recipient = recipientEmail.Trim();
        if (string.IsNullOrWhiteSpace(recipient))
        {
            return new OrderEmailSendResult(false, "No recipient email address is available.");
        }

        var smtp = await smtpSettingsProvider.GetAsync();
        if (!smtp.IsConfigured)
        {
            const string msg = "SMTP email delivery is not enabled or configured.";
            logger.LogInformation("Skipping order claim OTP email to {Recipient}: {Reason}", recipient, msg);
            return new OrderEmailSendResult(false, msg);
        }

        var payload = BuildOrderClaimOtpEmail(
            recipientEmail: recipient,
            otpCode: otpCode,
            productEdition: productEdition,
            orderCreatedAtUtc: orderCreatedAtUtc,
            customerLocale: customerLocale,
            isSandbox: isSandbox,
            localizer: localizer,
            configuredFromDisplayName: smtp.FromDisplayName);

        try
        {
            await emailTransport.SendAsync(smtp, payload, cancellationToken);
            logger.LogInformation(
                "Sent order claim verification code email to {Recipient} (locale={Locale}).",
                recipient, NormalizeLocale(customerLocale) ?? "en-US");
            return new OrderEmailSendResult(true, null);
        }
        catch (Exception ex)
        {
            var err = Truncate($"SMTP delivery failed: {ex.Message}", 500);
            logger.LogWarning(ex, "Failed to send order claim verification code email to {Recipient}.", recipient);
            return new OrderEmailSendResult(false, err);
        }
    }

    public static EmailMessagePayload BuildOrderClaimOtpEmail(
        string recipientEmail,
        string otpCode,
        string productEdition,
        DateTime orderCreatedAtUtc,
        string? customerLocale,
        bool isSandbox,
        IStringLocalizer? localizer = null,
        string? configuredFromDisplayName = null)
    {
        var culture = ResolveEmailCulture(customerLocale);
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            return BuildOrderClaimOtpEmailCore(
                recipientEmail.Trim(),
                otpCode.Trim(),
                productEdition,
                orderCreatedAtUtc,
                isSandbox,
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

    private static EmailMessagePayload BuildOrderClaimOtpEmailCore(
        string recipientEmail,
        string otpCode,
        string productEdition,
        DateTime orderCreatedAtUtc,
        bool isSandbox,
        CultureInfo culture,
        IStringLocalizer emailLocalizer,
        string? configuredFromDisplayName)
    {
        var isRtl = culture.TextInfo.IsRightToLeft;
        var dir = isRtl ? "rtl" : "ltr";
        var textAlign = isRtl ? "right" : "left";
        var borderStartSide = isRtl ? "border-right" : "border-left";
        var editionDisplay = DevicePresentationHelper.GetEditionDisplayName(productEdition);
        var orderDateText = orderCreatedAtUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " UTC";

        var baseSubject = emailLocalizer["Your Order Verification Code"].Value;
        var subject = isSandbox
            ? emailLocalizer["[Sandbox Test] {0}", baseSubject].Value
            : baseSubject;
        var heading = emailLocalizer["Verify your guest order"].Value;
        var intro = emailLocalizer["Enter this 6-digit verification code in the AnduinOS License Center to link your order, activated computers, and official support to your account."].Value;
        var expiryNote = emailLocalizer["This code expires in 10 minutes and can only be used once."].Value;
        var safetyNote = emailLocalizer["If you did not request this code (for example, on a shared or borrowed computer), you can safely ignore this email — your license will remain unchanged and protected."].Value;
        var productLabel = emailLocalizer["Product"].Value;
        var orderDateLabel = emailLocalizer["Order Date"].Value;
        var keepRecordsText = emailLocalizer["Keep this email for your records."].Value;
        var trimmedFrom = configuredFromDisplayName?.Trim();
        var fromDisplayName = string.IsNullOrEmpty(trimmedFrom) ||
                              string.Equals(trimmedFrom, "AnduinOS License Center", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(trimmedFrom, "AnduinOS Licensing Center", StringComparison.OrdinalIgnoreCase)
            ? emailLocalizer["AnduinOS License Center"].Value
            : trimmedFrom;

        var headerBg = isSandbox ? "#f7c948" : "#175cd3";
        var headerFg = isSandbox ? "#382600" : "#ffffff";
        var headerTitle = isSandbox
            ? Encode(emailLocalizer["AnduinOS 2 Pro · Sandbox Test"].Value)
            : "AnduinOS 2 Pro";

        var text = new StringBuilder();
        if (isSandbox)
        {
            text.AppendLine(emailLocalizer["[SANDBOX TEST ORDER — No real money was charged]"].Value);
            text.AppendLine();
        }

        text.AppendLine(heading);
        text.AppendLine();
        text.AppendLine(intro);
        text.AppendLine();
        text.AppendLine($"  {otpCode}");
        text.AppendLine();
        text.AppendLine(expiryNote);
        text.AppendLine($"{productLabel}: {editionDisplay}");
        text.AppendLine($"{orderDateLabel}: {orderDateText}");
        text.AppendLine();
        text.AppendLine(safetyNote);

        var summaryRows = new StringBuilder();
        AppendSummaryRow(summaryRows, productLabel, editionDisplay, textAlign, forceLtr: true);
        AppendSummaryRow(summaryRows, orderDateLabel, orderDateText, textAlign, forceLtr: true);

        var sandboxNoticeHtml = isSandbox
            ? $"<p style=\"margin:0 0 18px;padding:10px 14px;background-color:#fffbeb;border:1px solid #fcd34d;border-radius:6px;font-size:13px;line-height:1.5;color:#92400e;\"><strong>{Encode(emailLocalizer["SANDBOX TEST ORDER"].Value)}</strong> &mdash; {Encode(emailLocalizer["No real money was charged."].Value)}</p>"
            : string.Empty;

        var html = $$"""
            <!doctype html>
            <html lang="{{Encode(culture.Name)}}" dir="{{dir}}">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{Encode(subject)}}</title></head>
            <body dir="{{dir}}" style="margin:0;padding:0;background-color:#f1f5f9;color:#172b4d;text-align:{{textAlign}};font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,'PingFang SC','Hiragino Sans GB','Microsoft YaHei','Hiragino Kaku Gothic ProN','Yu Gothic','Malgun Gothic','Noto Sans Arabic',Arial,Helvetica,sans-serif;">
            <div style="display:none;max-height:0;overflow:hidden;opacity:0;mso-hide:all;">{{Encode(expiryNote)}}&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;</div>
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;">
            <tr><td align="center" style="padding:24px 12px;">
            <table role="presentation" width="600" bgcolor="#ffffff" cellspacing="0" cellpadding="0" dir="{{dir}}" style="width:100%;max-width:600px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;text-align:{{textAlign}};">
              <tr>
                <td style="padding:18px 28px;background-color:{{headerBg}};border-radius:12px 12px 0 0;color:{{headerFg}};font-size:18px;font-weight:bold;letter-spacing:-0.01em;">
                  {{headerTitle}}
                </td>
              </tr>
              <tr>
                <td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#172b4d;">
                  <h1 style="margin:0 0 8px;font-size:24px;line-height:1.3;color:#102a43;">{{Encode(heading)}}</h1>
                  <p style="margin:0 0 20px;font-size:15px;line-height:1.6;color:#526579;">{{Encode(intro)}}</p>
                  {{sandboxNoticeHtml}}
                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 18px;background-color:#f8fafc;border:1px solid #cbd5e1;{{borderStartSide}}:4px solid #175cd3;border-radius:8px;">
                    <tr>
                      <td style="padding:20px;text-align:center;">
                        <div dir="ltr" style="font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;font-size:32px;font-weight:700;letter-spacing:8px;color:#0f172a;unicode-bidi:isolate;">{{Encode(otpCode)}}</div>
                      </td>
                    </tr>
                  </table>
                  <p style="margin:0 0 18px;font-size:13px;line-height:1.55;color:#526579;">{{Encode(expiryNote)}}</p>
                  <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 18px;table-layout:fixed;border-collapse:collapse;font-size:13px;line-height:1.6;">
                    {{summaryRows}}
                  </table>
                  <p style="margin:0;padding:12px 14px;background-color:#f8fafc;border:1px solid #e2e8f0;border-radius:8px;font-size:12px;line-height:1.55;color:#475569;">{{Encode(safetyNote)}}</p>
                </td>
              </tr>
              <tr>
                <td style="padding:16px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;border-radius:0 0 12px 12px;font-size:12px;line-height:1.6;color:#526579;">
                  {{Encode(keepRecordsText)}}
                </td>
              </tr>
            </table>
            </td></tr>
            </table>
            </body>
            </html>
            """;

        return new EmailMessagePayload(
            ToAddress: recipientEmail,
            Subject: subject,
            TextBody: text.ToString(),
            HtmlBody: html,
            CultureName: culture.Name,
            FromDisplayName: fromDisplayName);
    }

    public static EmailMessagePayload BuildFulfillmentEmail(
        CommerceOrder order,
        IReadOnlyList<LicenseCode> activeCodes,
        string portalBaseUrl,
        IStringLocalizer? localizer = null,
        string? configuredFromDisplayName = null,
        string? emailClaimToken = null)
    {
        var culture = ResolveEmailCulture(order.CustomerLocale);
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = culture;
        try
        {
            return BuildFulfillmentEmailCore(
                order,
                activeCodes,
                portalBaseUrl,
                culture,
                localizer ?? PassthroughLocalizer.Instance,
                configuredFromDisplayName,
                emailClaimToken);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static EmailMessagePayload BuildFulfillmentEmailCore(
        CommerceOrder order,
        IReadOnlyList<LicenseCode> activeCodes,
        string portalBaseUrl,
        CultureInfo culture,
        IStringLocalizer emailLocalizer,
        string? configuredFromDisplayName,
        string? emailClaimToken)
    {
        var isSandbox = order.Environment == CommerceEnvironment.Sandbox;
        var isRtl = culture.TextInfo.IsRightToLeft;
        var dir = isRtl ? "rtl" : "ltr";
        var textAlign = isRtl ? "right" : "left";
        var borderStartSide = isRtl ? "border-right" : "border-left";
        var primaryButtonMargin = isRtl ? "0 0 8px 10px" : "0 10px 8px 0";

        var formattedCodes = activeCodes
            .Select(c => LicenseCodeFormatter.FormatDisplay(c.Code))
            .ToList();

        var baseSubject = formattedCodes.Count == 1
            ? emailLocalizer["Your AnduinOS 2 Pro Activation Code"].Value
            : emailLocalizer["Your AnduinOS 2 Pro Activation Codes"].Value;
        var subject = isSandbox
            ? emailLocalizer["[Sandbox Test] {0}", baseSubject].Value
            : baseSubject;

        var amountFormatted = CurrencyFormatter.FormatMinorAmount(order.TotalMinor, order.CurrencyCode);
        var supportExpiry = activeCodes
            .Where(c => c.SupportExpiresAtUtc.HasValue)
            .Select(c => c.SupportExpiresAtUtc!.Value)
            .OrderByDescending(d => d)
            .FirstOrDefault();
        var supportExpiryText = supportExpiry != default
            ? supportExpiry.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " UTC"
            : emailLocalizer["1 year from purchase"].Value;
        var isBound = !string.IsNullOrWhiteSpace(order.UserId);
        var myLicensesUrl = $"{portalBaseUrl}/MyLicenses";
        var benefitsUrl = $"{portalBaseUrl}/Benefits";
        var hasSignedEmailClaim = !isBound &&
                                  !string.IsNullOrWhiteSpace(emailClaimToken) &&
                                  order.Id > 0 &&
                                  emailClaimToken.Trim().Length >= PaddleWebhookService.MinClaimTokenLength;
        var certificatePortalUrl = isBound
            ? myLicensesUrl
            : hasSignedEmailClaim
                ? $"{myLicensesUrl}?emailClaim={order.Id}.{Uri.EscapeDataString(emailClaimToken!.Trim())}"
                : $"{myLicensesUrl}?redeem=true";
        const string docsUrl = "https://docs.anduinos.com";
        const string downloadIsoUrl = "https://www.anduinos.com";

        var instructions = emailLocalizer["Enter this code during setup or in AnduinOS's built-in activation tool. Covers up to 7 active PCs for one individual user on the AnduinOS 2.x series."].Value;
        var sameIsoNote = emailLocalizer["AnduinOS 2 and Pro share the same ISO — already installed? Enter your code in About AnduinOS to upgrade without reinstalling."].Value;
        var guestClaimNote = !isBound
            ? emailLocalizer["Purchased without signing in? After signing in to the license portal, click the link above (or enter your 20-character activation code) to unlock device management and official support."].Value
            : string.Empty;
        var benefitsLabel = emailLocalizer["Explore Your Pro Benefits"].Value;
        var downloadIsoLabel = emailLocalizer["Download AnduinOS 2 ISO"].Value;
        var installGuideLabel = emailLocalizer["Installation Guide"].Value;
        var manageLabel = emailLocalizer["Manage Devices & Support"].Value;
        var printableCoaLabel = emailLocalizer["Printable Certificate of Authenticity"].Value;
        var accountLabel = emailLocalizer["Account"].Value;
        var linkedAccountText = emailLocalizer["Linked to your Aiursoft account"].Value;
        var orderSummaryTitle = emailLocalizer["Order Summary"].Value;
        var productLabel = emailLocalizer["Product"].Value;
        var amountPaidLabel = emailLocalizer["Amount Paid"].Value;
        var transactionIdLabel = emailLocalizer["Transaction ID"].Value;
        var invoiceLabel = emailLocalizer["Invoice"].Value;
        var supportUntilLabel = emailLocalizer["Support Until"].Value;
        var merchantLabel = emailLocalizer["Merchant of Record"].Value;
        var supplierLabel = emailLocalizer["Supplier"].Value;
        var keepRecordsText = emailLocalizer["Keep this email for your records."].Value;
        var invoicesRefundsLabel = emailLocalizer["Invoices & refunds"].Value;
        var termsLabel = emailLocalizer["Terms"].Value;
        var privacyLabel = emailLocalizer["Privacy"].Value;
        var refundPolicyLabel = emailLocalizer["Refund Policy"].Value;

        // Plain-text version
        var text = new StringBuilder();
        if (isSandbox)
        {
            text.AppendLine(emailLocalizer["[SANDBOX TEST ORDER — No real money was charged]"].Value);
            text.AppendLine();
        }

        text.AppendLine(formattedCodes.Count == 1
            ? emailLocalizer["Your AnduinOS 2 Pro activation code:"].Value
            : emailLocalizer["Your AnduinOS 2 Pro activation codes:"].Value);
        foreach (var code in formattedCodes)
        {
            text.AppendLine($"  {code}");
        }

        text.AppendLine();
        text.AppendLine(instructions);
        text.AppendLine(sameIsoNote);
        text.AppendLine();
        text.AppendLine($"{benefitsLabel}: {benefitsUrl}");
        text.AppendLine($"{downloadIsoLabel}: {downloadIsoUrl}");
        text.AppendLine($"{installGuideLabel}: {docsUrl}");
        text.AppendLine($"{manageLabel}: {certificatePortalUrl}");
        text.AppendLine($"{printableCoaLabel}: {certificatePortalUrl}");
        if (isBound)
        {
            text.AppendLine($"{accountLabel}: {linkedAccountText}");
        }
        else
        {
            text.AppendLine(guestClaimNote);
        }

        text.AppendLine();
        text.AppendLine($"{orderSummaryTitle}:");
        text.AppendLine($"  {productLabel}: AnduinOS 2 Pro × {order.Quantity}");
        text.AppendLine($"  {amountPaidLabel}: {amountFormatted}");
        text.AppendLine($"  {transactionIdLabel}: {order.ProviderTransactionId}");
        if (!string.IsNullOrWhiteSpace(order.ProviderInvoiceNumber))
        {
            text.AppendLine($"  {invoiceLabel}: {order.ProviderInvoiceNumber}");
        }

        text.AppendLine($"  {supportUntilLabel}: {supportExpiryText}");
        text.AppendLine($"  {merchantLabel}: {order.SellerParty}");
        text.AppendLine($"  {supplierLabel}: {order.OurLegalEntity}");
        text.AppendLine();
        text.AppendLine(keepRecordsText);
        text.AppendLine($"{invoicesRefundsLabel}: https://paddle.net/ | {termsLabel}: https://www.anduinos.com/terms.html | {privacyLabel}: https://www.anduinos.com/privacy.html | {refundPolicyLabel}: https://www.anduinos.com/refund.html");

        // HTML version (table-based, minimal & scannable, aligned with AlertCenter & DMS)
        var headerBg = isSandbox ? "#f7c948" : "#175cd3";
        var headerFg = isSandbox ? "#382600" : "#ffffff";
        var headerTitle = isSandbox
            ? Encode(emailLocalizer["AnduinOS 2 Pro · Sandbox Test"].Value)
            : "AnduinOS 2 Pro";
        var headingText = formattedCodes.Count == 1
            ? emailLocalizer["Your activation code"].Value
            : emailLocalizer["Your activation codes"].Value;

        var codeRows = new StringBuilder();
        for (var i = 0; i < formattedCodes.Count; i++)
        {
            var topPadding = i == 0 ? "0" : "10px";
            codeRows.AppendLine(
                $"<div dir=\"ltr\" style=\"padding-top:{topPadding};font-family:ui-monospace,SFMono-Regular,Menlo,Monaco,Consolas,'Courier New',monospace;font-size:22px;font-weight:700;letter-spacing:2px;color:#0f172a;text-align:{textAlign};unicode-bidi:isolate;overflow-wrap:anywhere;word-break:break-word;\">{Encode(formattedCodes[i])}</div>");
        }

        var sandboxNoticeHtml = isSandbox
            ? $"<p style=\"margin:0 0 18px;padding:10px 14px;background-color:#fffbeb;border:1px solid #fcd34d;border-radius:6px;font-size:13px;line-height:1.5;color:#92400e;\"><strong>{Encode(emailLocalizer["SANDBOX TEST ORDER"].Value)}</strong> &mdash; {Encode(emailLocalizer["No real money was charged."].Value)}</p>"
            : string.Empty;

        var summaryRows = new StringBuilder();
        AppendSummaryRow(summaryRows, productLabel, $"AnduinOS 2 Pro &times; {order.Quantity}", textAlign, rawValue: true, forceLtr: true);
        AppendSummaryRow(summaryRows, amountPaidLabel, amountFormatted, textAlign, forceLtr: true);
        AppendSummaryRow(summaryRows, transactionIdLabel, order.ProviderTransactionId, textAlign, forceLtr: true);
        if (!string.IsNullOrWhiteSpace(order.ProviderInvoiceNumber))
        {
            AppendSummaryRow(summaryRows, invoiceLabel, order.ProviderInvoiceNumber, textAlign, forceLtr: true);
        }

        AppendSummaryRow(summaryRows, supportUntilLabel, supportExpiryText, textAlign, forceLtr: supportExpiry != default);
        if (isBound)
        {
            AppendSummaryRow(summaryRows, accountLabel, linkedAccountText, textAlign);
        }

        AppendSummaryRow(summaryRows, merchantLabel, order.SellerParty, textAlign, forceLtr: true);
        AppendSummaryRow(summaryRows, supplierLabel, order.OurLegalEntity, textAlign, forceLtr: true);

        var coaQuestion = emailLocalizer["Want to print your official Certificate of Authenticity & 70×21mm case label?"].Value;
        var coaLinkText = emailLocalizer["Open your license portal to view or print anytime"].Value;
        var trimmedFrom = configuredFromDisplayName?.Trim();
        var fromDisplayName = string.IsNullOrEmpty(trimmedFrom) ||
                              string.Equals(trimmedFrom, "AnduinOS License Center", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(trimmedFrom, "AnduinOS Licensing Center", StringComparison.OrdinalIgnoreCase)
            ? emailLocalizer["AnduinOS License Center"].Value
            : trimmedFrom;
        var preheaderText = isSandbox
            ? $"{emailLocalizer["SANDBOX TEST ORDER"].Value} — {instructions}"
            : instructions;

        var html = $$"""
            <!doctype html>
            <html lang="{{Encode(culture.Name)}}" dir="{{dir}}">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{Encode(subject)}}</title></head>
            <body dir="{{dir}}" style="margin:0;padding:0;background-color:#f1f5f9;color:#172b4d;text-align:{{textAlign}};font-family:-apple-system,BlinkMacSystemFont,'Segoe UI',Roboto,'PingFang SC','Hiragino Sans GB','Microsoft YaHei','Hiragino Kaku Gothic ProN','Yu Gothic','Malgun Gothic','Noto Sans Arabic',Arial,Helvetica,sans-serif;">
            <div style="display:none;max-height:0;overflow:hidden;opacity:0;mso-hide:all;">{{Encode(preheaderText)}}&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;&#847;&zwnj;&nbsp;</div>
            <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="background-color:#f1f5f9;">
            <tr><td align="center" style="padding:24px 12px;">
            <table role="presentation" width="600" bgcolor="#ffffff" cellspacing="0" cellpadding="0" dir="{{dir}}" style="width:100%;max-width:600px;background-color:#ffffff;border:1px solid #dce3ed;border-radius:12px;text-align:{{textAlign}};">
              <tr>
                <td style="padding:18px 28px;background-color:{{headerBg}};border-radius:12px 12px 0 0;color:{{headerFg}};font-size:18px;font-weight:bold;letter-spacing:-0.01em;">
                  {{headerTitle}}
                </td>
              </tr>
              <tr>
                <td bgcolor="#ffffff" style="padding:28px;background-color:#ffffff;color:#172b4d;">
                  <h1 style="margin:0 0 8px;font-size:24px;line-height:1.3;color:#102a43;">{{Encode(headingText)}}</h1>
                  <p style="margin:0 0 20px;font-size:15px;line-height:1.6;color:#526579;">{{Encode(instructions)}}</p>
                  {{sandboxNoticeHtml}}
                  <table role="presentation" width="100%" cellspacing="0" cellpadding="0" style="width:100%;margin:0 0 22px;background-color:#f8fafc;border:1px solid #cbd5e1;{{borderStartSide}}:4px solid #175cd3;border-radius:8px;">
                    <tr>
                      <td style="padding:18px 20px;">
                        {{codeRows}}
                      </td>
                    </tr>
                  </table>
                  <div style="margin:0 0 18px;font-size:0;">
                    <a href="{{Encode(benefitsUrl)}}" style="display:inline-block;margin:{{primaryButtonMargin}};background-color:#175cd3;border:1px solid #175cd3;padding:11px 20px;color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;line-height:1.25;border-radius:6px;">{{Encode(benefitsLabel)}}</a>
                    <a href="{{Encode(docsUrl)}}" style="display:inline-block;margin:{{primaryButtonMargin}};border:1px solid #cbd5e1;padding:11px 18px;color:#334155;background-color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;line-height:1.25;border-radius:6px;">{{Encode(installGuideLabel)}}</a>
                    <a href="{{Encode(certificatePortalUrl)}}" style="display:inline-block;margin:0 0 8px 0;border:1px solid #cbd5e1;padding:11px 18px;color:#334155;background-color:#ffffff;text-decoration:none;font-size:14px;font-weight:bold;line-height:1.25;border-radius:6px;">{{Encode(manageLabel)}}</a>
                  </div>
                  <p style="margin:0 0 12px;font-size:13px;line-height:1.55;color:#526579;">
                    {{Encode(sameIsoNote)}} <a href="{{Encode(downloadIsoUrl)}}" style="color:#175cd3;text-decoration:underline;">{{Encode(downloadIsoLabel)}}</a>
                  </p>
                  {{(!isBound ? $"<p style=\"margin:0 0 12px;padding:10px 14px;background-color:#eff6ff;border:1px solid #bfdbfe;border-radius:6px;font-size:13px;line-height:1.55;color:#1e3a8a;\">{Encode(guestClaimNote)}</p>" : string.Empty)}}
                  <p style="margin:0 0 22px;font-size:13px;line-height:1.55;color:#526579;">
                    {{Encode(coaQuestion)}} <a href="{{Encode(certificatePortalUrl)}}" style="color:#175cd3;text-decoration:underline;">{{Encode(coaLinkText)}}</a>
                  </p>
                  <h2 style="margin:0 0 10px;font-size:14px;line-height:1.5;color:#102a43;">{{Encode(orderSummaryTitle)}}</h2>
                  <table width="100%" cellspacing="0" cellpadding="0" style="width:100%;table-layout:fixed;border-collapse:collapse;font-size:13px;line-height:1.6;">
                    {{summaryRows}}
                  </table>
                </td>
              </tr>
              <tr>
                <td style="padding:16px 28px;background-color:#f8fafc;border-top:1px solid #e2e8f0;border-radius:0 0 12px 12px;font-size:12px;line-height:1.6;color:#526579;">
                  {{Encode(keepRecordsText)}} {{Encode(invoicesRefundsLabel)}}: <a href="https://paddle.net/" dir="ltr" style="color:#175cd3;text-decoration:underline;">paddle.net</a> &middot; <a href="https://www.anduinos.com/terms.html" style="color:#175cd3;text-decoration:underline;">{{Encode(termsLabel)}}</a> &middot; <a href="https://www.anduinos.com/privacy.html" style="color:#175cd3;text-decoration:underline;">{{Encode(privacyLabel)}}</a> &middot; <a href="https://www.anduinos.com/refund.html" style="color:#175cd3;text-decoration:underline;">{{Encode(refundPolicyLabel)}}</a>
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
        bool forceLtr = false)
    {
        var encodedValue = rawValue ? value : Encode(value);
        var innerValue = forceLtr
            ? $"<span dir=\"ltr\" style=\"unicode-bidi:isolate;\">{encodedValue}</span>"
            : encodedValue;
        html.AppendLine("<tr>");
        html.AppendLine($"<th scope=\"row\" style=\"width:36%;padding:9px 12px;text-align:{textAlign};vertical-align:top;background-color:#f1f5f9;color:#334155;border:1px solid #e2e8f0;font-weight:600;overflow-wrap:anywhere;word-break:break-word;\">{Encode(label)}</th>");
        html.AppendLine($"<td style=\"padding:9px 12px;text-align:{textAlign};vertical-align:top;background-color:#ffffff;color:#102a43;border:1px solid #e2e8f0;overflow-wrap:anywhere;word-break:break-word;\">{innerValue}</td>");
        html.AppendLine("</tr>");
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..maxLength];
    }

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8}){0,2}$")]
    private static partial Regex LocaleTagRegex();
}
