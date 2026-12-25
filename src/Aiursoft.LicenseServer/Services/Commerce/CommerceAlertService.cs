using System.Security.Cryptography;
using System.Text;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.Scanner.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Services.Commerce;

public sealed record CommerceOrderAlertSnapshot(
    int OrderId,
    CommerceEnvironment Environment,
    string ProviderTransactionId,
    string? CustomerEmail,
    int Quantity,
    long TotalMinor,
    string CurrencyCode,
    DateTime OccurredAtUtc)
{
    public static CommerceOrderAlertSnapshot FromOrder(CommerceOrder order, DateTime? occurredAtUtc = null) =>
        new(
            OrderId: order.Id,
            Environment: order.Environment,
            ProviderTransactionId: order.ProviderTransactionId,
            CustomerEmail: order.CustomerEmail,
            Quantity: order.Quantity,
            TotalMinor: order.TotalMinor,
            CurrencyCode: order.CurrencyCode,
            OccurredAtUtc: occurredAtUtc ?? DateTime.UtcNow);
}

public class CommerceAlertService(
    ISupportAlertCenterClient alertCenter,
    IAlertCenterSettingsProvider settingsProvider,
    ILogger<CommerceAlertService> logger) : IScopedDependency
{
    public const string FulfillmentFailedKind = "fulfillment_failed";
    public const string EmailDeliveryFailedKind = "email_delivery_failed";
    public const string ChargebackApprovedKind = "chargeback_approved";

    public static Guid ComputeDeterministicReportId(int orderId, string alertKind)
    {
        var input = $"licenseserver:commerce:{orderId}:{alertKind.Trim().ToLowerInvariant()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        // Set RFC 4122 version (5-like deterministic) and variant bits for valid GUID formatting.
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    public static bool IsPoolExhaustedOrUninitializedError(string? errorDetail)
    {
        if (string.IsNullOrWhiteSpace(errorDetail))
        {
            return false;
        }

        return errorDetail.Contains("No available activation codes", StringComparison.OrdinalIgnoreCase) ||
               errorDetail.Contains("pool is not initiated", StringComparison.OrdinalIgnoreCase) ||
               errorDetail.Contains("out of stock", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string?> BuildInvestigateUrlAsync(string transactionId)
    {
        var settings = await settingsProvider.GetAsync();
        if (string.IsNullOrWhiteSpace(settings.PublicBaseUrl))
        {
            return null;
        }

        var trimmed = settings.PublicBaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return $"{trimmed}/CommerceAdmin/Index?searchQuery={Uri.EscapeDataString(transactionId)}";
    }

    public async Task TryNotifyFulfillmentFailedAsync(
        CommerceOrderAlertSnapshot snapshot,
        string errorDetail)
    {
        if (snapshot.Environment != CommerceEnvironment.Live)
        {
            return;
        }

        var level = IsPoolExhaustedOrUninitializedError(errorDetail)
            ? SupportTicket.Sev1
            : SupportTicket.Sev2;
        var amountFormatted = CurrencyFormatter.FormatMinorAmount(snapshot.TotalMinor, snapshot.CurrencyCode);
        var title = $"[Commerce] Live order #{snapshot.OrderId} ({snapshot.ProviderTransactionId}) fulfillment failed";
        var content = string.Join("\n",
        [
            $"A paid Live Paddle order failed automatic license fulfillment and requires attention.",
            string.Empty,
            $"- Order ID: #{snapshot.OrderId}",
            $"- Paddle Transaction: {snapshot.ProviderTransactionId}",
            $"- Amount: {amountFormatted} (Qty: {snapshot.Quantity})",
            $"- Customer Email: {snapshot.CustomerEmail ?? "(not provided)"}",
            $"- Failure Reason: {Truncate(errorDetail, 600)}",
            string.Empty,
            "Action: Open Commerce Admin via Investigate URL to review the order and retry fulfillment once resolved."
        ]);

        var metadata = new JObject
        {
            ["source"] = "licenseserver",
            ["subsystem"] = "commerce",
            ["alert_kind"] = FulfillmentFailedKind,
            ["order_id"] = snapshot.OrderId.ToString(),
            ["transaction_id"] = snapshot.ProviderTransactionId
        };
        var context = new JObject
        {
            ["orderId"] = snapshot.OrderId,
            ["transactionId"] = snapshot.ProviderTransactionId,
            ["customerEmail"] = snapshot.CustomerEmail ?? string.Empty,
            ["quantity"] = snapshot.Quantity,
            ["amount"] = amountFormatted,
            ["error"] = Truncate(errorDetail, 600)
        };

        await TryCreateIncidentAsync(snapshot, FulfillmentFailedKind, level, title, content, metadata, context);
    }

    public async Task TryNotifyEmailDeliveryFailedAsync(
        CommerceOrderAlertSnapshot snapshot,
        string errorDetail)
    {
        if (snapshot.Environment != CommerceEnvironment.Live)
        {
            return;
        }

        var amountFormatted = CurrencyFormatter.FormatMinorAmount(snapshot.TotalMinor, snapshot.CurrencyCode);
        var title = $"[Commerce] Live order #{snapshot.OrderId} ({snapshot.ProviderTransactionId}) activation email failed";
        var content = string.Join("\n",
        [
            "License fulfillment succeeded for a Live Paddle order, but the activation code email failed to send.",
            string.Empty,
            $"- Order ID: #{snapshot.OrderId}",
            $"- Paddle Transaction: {snapshot.ProviderTransactionId}",
            $"- Amount: {amountFormatted} (Qty: {snapshot.Quantity})",
            $"- Customer Email: {snapshot.CustomerEmail ?? "(not provided)"}",
            $"- SMTP Error: {Truncate(errorDetail, 600)}",
            string.Empty,
            "Action: Check SMTP configuration/health and use 'Resend Email' in Commerce Admin."
        ]);

        var metadata = new JObject
        {
            ["source"] = "licenseserver",
            ["subsystem"] = "commerce",
            ["alert_kind"] = EmailDeliveryFailedKind,
            ["order_id"] = snapshot.OrderId.ToString(),
            ["transaction_id"] = snapshot.ProviderTransactionId
        };
        var context = new JObject
        {
            ["orderId"] = snapshot.OrderId,
            ["transactionId"] = snapshot.ProviderTransactionId,
            ["customerEmail"] = snapshot.CustomerEmail ?? string.Empty,
            ["quantity"] = snapshot.Quantity,
            ["amount"] = amountFormatted,
            ["error"] = Truncate(errorDetail, 600)
        };

        await TryCreateIncidentAsync(snapshot, EmailDeliveryFailedKind, SupportTicket.Sev3, title, content, metadata, context);
    }

    public async Task TryNotifyChargebackApprovedAsync(
        CommerceOrderAlertSnapshot snapshot,
        string adjustmentId,
        long adjustmentTotalMinor,
        int revokedCodeCount)
    {
        if (snapshot.Environment != CommerceEnvironment.Live)
        {
            return;
        }

        var amountFormatted = CurrencyFormatter.FormatMinorAmount(
            adjustmentTotalMinor > 0 ? adjustmentTotalMinor : snapshot.TotalMinor,
            snapshot.CurrencyCode);
        var title = $"[Commerce] Live chargeback approved for order #{snapshot.OrderId} ({snapshot.ProviderTransactionId})";
        var content = string.Join("\n",
        [
            "Paddle reported an approved chargeback on a Live order. Commercial entitlements have been automatically revoked.",
            string.Empty,
            $"- Order ID: #{snapshot.OrderId}",
            $"- Paddle Transaction: {snapshot.ProviderTransactionId}",
            $"- Adjustment ID: {adjustmentId}",
            $"- Disputed Amount: {amountFormatted}",
            $"- Customer Email: {snapshot.CustomerEmail ?? "(not provided)"}",
            $"- Revoked License Codes: {revokedCodeCount}",
            string.Empty,
            "Action: Review order details in Commerce Admin and Paddle Dashboard if follow-up is needed."
        ]);

        var metadata = new JObject
        {
            ["source"] = "licenseserver",
            ["subsystem"] = "commerce",
            ["alert_kind"] = ChargebackApprovedKind,
            ["order_id"] = snapshot.OrderId.ToString(),
            ["transaction_id"] = snapshot.ProviderTransactionId,
            ["adjustment_id"] = adjustmentId
        };
        var context = new JObject
        {
            ["orderId"] = snapshot.OrderId,
            ["transactionId"] = snapshot.ProviderTransactionId,
            ["adjustmentId"] = adjustmentId,
            ["customerEmail"] = snapshot.CustomerEmail ?? string.Empty,
            ["disputedAmount"] = amountFormatted,
            ["revokedCodeCount"] = revokedCodeCount
        };

        await TryCreateIncidentAsync(
            snapshot,
            $"{ChargebackApprovedKind}:{adjustmentId}",
            SupportTicket.Sev3,
            title,
            content,
            metadata,
            context);
    }

    private async Task TryCreateIncidentAsync(
        CommerceOrderAlertSnapshot snapshot,
        string alertKind,
        string level,
        string title,
        string content,
        JObject metadata,
        JObject context)
    {
        try
        {
            if (!await alertCenter.IsConfiguredAsync())
            {
                return;
            }

            var investigateUrl = await BuildInvestigateUrlAsync(snapshot.ProviderTransactionId);
            var reportId = ComputeDeterministicReportId(snapshot.OrderId, alertKind);
            var occurredAtUtc = DateTime.SpecifyKind(snapshot.OccurredAtUtc, DateTimeKind.Utc);

            var request = new CreateIncidentRequest
            {
                ReportId = reportId,
                Title = Truncate(title, 200),
                Content = Truncate(content, 4000),
                Level = level,
                OccurredAtUtc = new DateTimeOffset(occurredAtUtc),
                InvestigateUrl = investigateUrl,
                Metadata = metadata,
                Context = context
            };

            var response = await alertCenter.CreateIncidentAsync(request);
            logger.LogInformation(
                "Created AlertCenter incident {IncidentId} ({Level}, kind={AlertKind}) for Live CommerceOrder #{OrderId} ({TransactionId}).",
                response.IncidentId,
                level,
                alertKind,
                snapshot.OrderId,
                snapshot.ProviderTransactionId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to report AlertCenter incident (kind={AlertKind}) for Live CommerceOrder #{OrderId} ({TransactionId}).",
                alertKind,
                snapshot.OrderId,
                snapshot.ProviderTransactionId);
        }
    }

    private static string Truncate(string input, int maxLength) =>
        input.Length <= maxLength ? input : input[..maxLength];
}
