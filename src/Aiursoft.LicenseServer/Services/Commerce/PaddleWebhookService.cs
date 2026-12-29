using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Services.Commerce;

public record PaddleWebhookProcessResult(
    bool Accepted,
    bool Duplicate,
    string EventId,
    string EventType,
    WebhookEventStatus Status,
    string Message,
    int? OrderId = null);

public record OrderRetryFulfillmentResult(
    bool Success,
    string Message);

public class PaddleWebhookService(
    TemplateDbContext db,
    LicenseManagementService licenseService,
    IPaddleApiClient paddleApiClient,
    OrderEmailService orderEmailService,
    ServiceTaskQueue taskQueue,
    ILogger<PaddleWebhookService> logger,
    CommerceAlertService? commerceAlertService = null) : IScopedDependency
{
    public const string FulfillmentEmailQueueName = "Paddle Order Emails";
    public const string RefundApologyEmailQueueName = "Refund Apology Emails";
    public const string CommerceAlertQueueName = "Commerce Alerts";
    private const int MaxAutoFulfillQuantity = 50;
    public const int MinClaimTokenLength = 24;

    // Serializes order upsert + license fulfillment so concurrent transaction.paid and
    // transaction.completed deliveries for the same transaction never collide or double-issue.
    // External I/O (Paddle customer lookup & SMTP email) runs strictly outside this lock.
    private static readonly SemaphoreSlim OrderFulfillmentLock = new(1, 1);

    // Prevents duplicate fulfillment emails when transaction.paid and transaction.completed race.
    private static readonly ConcurrentDictionary<int, byte> InFlightEmailOrders = new();

    // Per-transaction cooldown for Paddle API pull-fallback syncs so polling cannot hammer upstream APIs.
    private static readonly ConcurrentDictionary<string, DateTime> RecentApiSyncAttempts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan ApiSyncCooldown = TimeSpan.FromSeconds(3);

    public static string? ComputeClaimTokenHash(string? claimToken)
    {
        if (string.IsNullOrWhiteSpace(claimToken))
        {
            return null;
        }

        var trimmed = claimToken.Trim();
        if (trimmed.Length < MinClaimTokenLength)
        {
            return null;
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return Convert.ToHexStringLower(hashBytes);
    }

    public static bool VerifyClaimToken(string? storedHash, string? candidateToken)
    {
        if (string.IsNullOrWhiteSpace(storedHash))
        {
            return false;
        }

        var candidateHash = ComputeClaimTokenHash(candidateToken);
        if (string.IsNullOrWhiteSpace(candidateHash))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(storedHash.Trim().ToLowerInvariant());
        var actualBytes = Encoding.UTF8.GetBytes(candidateHash);
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    public static string? ComputeUserBindToken(string? userId, string? secret)
    {
        if (string.IsNullOrWhiteSpace(userId) || string.IsNullOrWhiteSpace(secret))
        {
            return null;
        }

        var keyBytes = Encoding.UTF8.GetBytes(secret.Trim());
        var payloadBytes = Encoding.UTF8.GetBytes($"user-bind:{userId.Trim()}");
        var hashBytes = HMACSHA256.HashData(keyBytes, payloadBytes);
        return Convert.ToHexStringLower(hashBytes);
    }

    public static bool VerifyUserBindToken(string? userId, string? candidateToken, string? secret)
    {
        if (string.IsNullOrWhiteSpace(userId) ||
            string.IsNullOrWhiteSpace(candidateToken) ||
            string.IsNullOrWhiteSpace(secret))
        {
            return false;
        }

        var expected = ComputeUserBindToken(userId, secret);
        if (string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(candidateToken.Trim().ToLowerInvariant());
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    public async Task<PaddleWebhookProcessResult> ProcessWebhookAsync(
        string rawBody,
        PaddleSettings settings,
        string? remoteIp,
        CancellationToken cancellationToken = default)
    {
        JObject root;
        try
        {
            root = JObject.Parse(rawBody);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Received malformed JSON on Paddle webhook endpoint.");
            return new PaddleWebhookProcessResult(
                Accepted: false,
                Duplicate: false,
                EventId: string.Empty,
                EventType: string.Empty,
                Status: WebhookEventStatus.Failed,
                Message: "Malformed JSON payload.");
        }

        var eventId = root["event_id"]?.Value<string>()?.Trim();
        var eventType = root["event_type"]?.Value<string>()?.Trim();
        var notificationId = root["notification_id"]?.Value<string>()?.Trim();
        var occurredAtUtc = ParseUtcDateTime(root["occurred_at"]?.Value<string>());
        var data = root["data"] as JObject;

        if (string.IsNullOrWhiteSpace(eventId) || string.IsNullOrWhiteSpace(eventType) || data == null)
        {
            return new PaddleWebhookProcessResult(
                Accepted: false,
                Duplicate: false,
                EventId: eventId ?? string.Empty,
                EventType: eventType ?? string.Empty,
                Status: WebhookEventStatus.Failed,
                Message: "Missing required Paddle webhook fields (event_id, event_type, or data).");
        }

        // Layer 1 idempotency: Webhook Inbox deduplication on (Environment, Channel, EventId).
        var webhookEvent = await db.CommerceWebhookEvents.FirstOrDefaultAsync(
            e => e.Environment == settings.Environment &&
                 e.Channel == LicenseIssueChannel.Paddle &&
                 e.EventId == eventId,
            cancellationToken);

        if (webhookEvent != null && webhookEvent.Status is WebhookEventStatus.Processed or WebhookEventStatus.Ignored)
        {
            logger.LogInformation(
                "Skipping duplicate Paddle webhook event {EventId} ({EventType}) in {Environment}.",
                eventId, eventType, settings.EnvironmentName);
            return new PaddleWebhookProcessResult(
                Accepted: true,
                Duplicate: true,
                EventId: eventId,
                EventType: eventType,
                Status: webhookEvent.Status,
                Message: "Duplicate webhook event ignored idempotently.");
        }

        var providerTransactionId = ExtractTransactionId(eventType, data);
        var providerAdjustmentId = eventType.StartsWith("adjustment.", StringComparison.OrdinalIgnoreCase)
            ? data["id"]?.Value<string>()?.Trim()
            : null;

        if (webhookEvent == null)
        {
            webhookEvent = new CommerceWebhookEvent
            {
                Environment = settings.Environment,
                Channel = LicenseIssueChannel.Paddle,
                EventId = eventId,
                EventType = eventType,
                NotificationId = notificationId,
                ProviderTransactionId = providerTransactionId,
                ProviderAdjustmentId = providerAdjustmentId,
                OccurredAtUtc = occurredAtUtc,
                ReceivedAtUtc = DateTime.UtcNow,
                Status = WebhookEventStatus.Received,
                RawPayload = rawBody
            };
            db.CommerceWebhookEvents.Add(webhookEvent);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Concurrent delivery of the exact same event_id hit the unique index.
                db.Entry(webhookEvent).State = EntityState.Detached;
                return new PaddleWebhookProcessResult(
                    Accepted: true,
                    Duplicate: true,
                    EventId: eventId,
                    EventType: eventType,
                    Status: WebhookEventStatus.Ignored,
                    Message: "Concurrent duplicate webhook event ignored idempotently.");
            }
        }
        else
        {
            // Reprocessing a previously failed event.
            webhookEvent.RawPayload = rawBody;
            webhookEvent.Status = WebhookEventStatus.Received;
            webhookEvent.ProcessingNote = null;
            await db.SaveChangesAsync(cancellationToken);
        }

        try
        {
            var (status, note, orderId) = eventType.ToLowerInvariant() switch
            {
                "transaction.paid" or "transaction.completed" =>
                    await HandleTransactionPaidOrCompletedAsync(eventId, eventType, data, settings, remoteIp, cancellationToken),
                "transaction.canceled" =>
                    await HandleTransactionCanceledAsync(eventId, data, settings, cancellationToken),
                "adjustment.created" or "adjustment.updated" =>
                    await HandleAdjustmentAsync(eventId, data, settings, remoteIp, cancellationToken),
                "payout.created" or "payout.paid" =>
                    (WebhookEventStatus.Ignored, "Payout settlement event recorded for reconciliation only (not recorded as duplicate sales revenue).", null),
                _ =>
                    (WebhookEventStatus.Ignored, $"Lifecycle event '{eventType}' recorded without fulfillment action.", null)
            };

            webhookEvent.Status = status;
            webhookEvent.ProcessingNote = Truncate(note, 1000);
            webhookEvent.ProcessedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);

            return new PaddleWebhookProcessResult(
                Accepted: true,
                Duplicate: false,
                EventId: eventId,
                EventType: eventType,
                Status: status,
                Message: note,
                OrderId: orderId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error processing Paddle webhook {EventId} ({EventType}).", eventId, eventType);
            webhookEvent.Status = WebhookEventStatus.Failed;
            webhookEvent.ProcessingNote = Truncate(ex.Message, 1000);
            webhookEvent.ProcessedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            throw;
        }
    }

    public static bool IsValidPaddleTransactionId(string? transactionId)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return false;
        }

        var trimmed = transactionId.Trim();
        if (trimmed.Length is < 10 or > 64 ||
            !trimmed.StartsWith("txn_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var i = 4; i < trimmed.Length; i++)
        {
            var c = trimmed[i];
            var isValidChar = (c >= 'a' && c <= 'z') ||
                              (c >= 'A' && c <= 'Z') ||
                              (c >= '0' && c <= '9') ||
                              c == '_';
            if (!isValidChar)
            {
                return false;
            }
        }

        return true;
    }

    public async Task<bool> TrySyncTransactionFromApiAsync(
        string transactionId,
        PaddleSettings settings,
        string? remoteIp,
        CancellationToken cancellationToken = default)
    {
        if (!settings.IsApiConfigured || !IsValidPaddleTransactionId(transactionId))
        {
            return false;
        }

        var trimmedTxId = transactionId.Trim();
        var cacheKey = $"{settings.Environment}:{trimmedTxId}";
        var now = DateTime.UtcNow;

        if (RecentApiSyncAttempts.TryGetValue(cacheKey, out var lastAttempt) &&
            now - lastAttempt < ApiSyncCooldown)
        {
            return false;
        }

        RecentApiSyncAttempts[cacheKey] = now;
        if (RecentApiSyncAttempts.Count > 512)
        {
            var cutoff = now - TimeSpan.FromMinutes(5);
            foreach (var entry in RecentApiSyncAttempts)
            {
                if (entry.Value < cutoff)
                {
                    RecentApiSyncAttempts.TryRemove(entry.Key, out _);
                }
            }
        }

        var txData = await paddleApiClient.GetTransactionAsync(settings, trimmedTxId, cancellationToken);
        if (txData == null)
        {
            return false;
        }

        var payloadTxId = txData["id"]?.Value<string>()?.Trim();
        if (!string.Equals(payloadTxId, trimmedTxId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var txStatus = txData["status"]?.Value<string>()?.Trim();
        if (!string.Equals(txStatus, "paid", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(txStatus, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var (status, note, orderId) = await HandleTransactionPaidOrCompletedAsync(
            eventId: $"api_sync:{trimmedTxId}",
            eventType: "transaction.api_sync",
            data: txData,
            settings: settings,
            remoteIp: remoteIp,
            cancellationToken: cancellationToken);

        if (status == WebhookEventStatus.Processed && orderId.HasValue)
        {
            logger.LogInformation(
                "Synchronized Paddle transaction {TransactionId} via API pull fallback in {Environment}: {Note}",
                trimmedTxId,
                settings.EnvironmentName,
                note);
            return true;
        }

        return false;
    }

    public async Task<OrderRetryFulfillmentResult> RetryFulfillmentAsync(
        int orderId,
        string actorUserId,
        string? remoteIp,
        CancellationToken cancellationToken = default)
    {
        CommerceOrder? order;
        bool fulfilled;
        string note;

        await OrderFulfillmentLock.WaitAsync(cancellationToken);
        try
        {
            order = await db.CommerceOrders
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            if (order == null)
            {
                return new OrderRetryFulfillmentResult(false, "Order not found.");
            }

            if (order.Status is CommerceOrderStatus.Fulfilled or CommerceOrderStatus.Refunded or CommerceOrderStatus.PartiallyRefunded)
            {
                return new OrderRetryFulfillmentResult(false, $"Order is already in status '{order.Status}'.");
            }

            if (order.Status is not (CommerceOrderStatus.Paid or CommerceOrderStatus.FulfillmentFailed))
            {
                return new OrderRetryFulfillmentResult(false, $"Only Paid or FulfillmentFailed orders can be retried (current status: {order.Status}).");
            }

            // Keep guest orders unbound so buyers or gift recipients can choose which account redeems the code.
            (fulfilled, note, _) = await FulfillOrderLicensesAsync(
                order,
                issuedByUserId: actorUserId,
                remoteIp: remoteIp,
                cancellationToken: cancellationToken);

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            OrderFulfillmentLock.Release();
        }

        if (fulfilled)
        {
            var emailNote = await TrySendFulfillmentEmailAndSaveAsync(order, cancellationToken);
            if (!string.IsNullOrWhiteSpace(emailNote))
            {
                note = $"{note} {emailNote}";
            }
        }

        return new OrderRetryFulfillmentResult(fulfilled, note);
    }

    public async Task<OrderRetryFulfillmentResult> ResendOrderEmailAsync(
        int orderId,
        string? localeOverride = null,
        CancellationToken cancellationToken = default)
    {
        var order = await db.CommerceOrders
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

        if (order == null)
        {
            return new OrderRetryFulfillmentResult(false, "Order not found.");
        }

        if (order.Status is not (CommerceOrderStatus.Fulfilled or CommerceOrderStatus.PartiallyRefunded))
        {
            return new OrderRetryFulfillmentResult(false, $"Cannot send activation email while order is in status '{order.Status}'.");
        }

        // FINANCIAL INVARIANT (MR !76): Always filter to Status == Issued before resending order emails.
        // Never leak revoked or refunded codes (for example, an exposed key replaced via RevokeAndReplaceAsync)
        // back to customers when an admin resends an order confirmation email.
        var orderLicenseCodes = await db.LicenseCodes
            .AsNoTracking()
            .Where(c => c.CommerceOrderId == order.Id && c.Status == LicenseCodeStatus.Issued)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

        if (orderLicenseCodes.Count == 0)
        {
            return new OrderRetryFulfillmentResult(false, "No active issued license codes are attached to this order.");
        }

        var normalizedOverride = OrderEmailService.NormalizeLocale(localeOverride);
        if (!string.IsNullOrWhiteSpace(normalizedOverride))
        {
            order.CustomerLocale = normalizedOverride;
        }

        var result = await orderEmailService.TrySendOrderFulfillmentEmailAsync(
            order,
            orderLicenseCodes,
            cancellationToken);
        order.UpdatedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        var effectiveLocale = OrderEmailService.NormalizeLocale(order.CustomerLocale) ?? "en-US";
        return result.Sent
            ? new OrderRetryFulfillmentResult(true, $"Activation email sent to {order.CustomerEmail} ({effectiveLocale}).")
            : new OrderRetryFulfillmentResult(false, result.ErrorMessage ?? "Failed to send activation email.");
    }

    private async Task<(WebhookEventStatus Status, string Note, int? OrderId)> HandleTransactionPaidOrCompletedAsync(
        string eventId,
        string eventType,
        JObject data,
        PaddleSettings settings,
        string? remoteIp,
        CancellationToken cancellationToken)
    {
        var transactionId = data["id"]?.Value<string>()?.Trim();
        var txStatus = data["status"]?.Value<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return (WebhookEventStatus.Failed, "Transaction payload is missing data.id.", null);
        }

        if (!string.Equals(txStatus, "paid", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(txStatus, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return (WebhookEventStatus.Ignored,
                $"Ignoring {eventType} for {transactionId} because transaction status is '{txStatus ?? "unknown"}' (not paid/completed).",
                null);
        }

        // Reject cross-environment payloads if custom_data.environment is explicitly tagged.
        var customData = data["custom_data"] as JObject;
        var taggedEnv = customData?["environment"]?.Value<string>()?.Trim();
        if (!string.IsNullOrWhiteSpace(taggedEnv) &&
            !string.Equals(taggedEnv, settings.EnvironmentName, StringComparison.OrdinalIgnoreCase))
        {
            return (WebhookEventStatus.Failed,
                $"Environment mismatch: webhook custom_data.environment='{taggedEnv}' does not match configured environment '{settings.EnvironmentName}'.",
                null);
        }

        // Fail-closed: require a configured Pro Price ID before issuing commercial licenses.
        if (string.IsNullOrWhiteSpace(settings.ProPriceId))
        {
            return (WebhookEventStatus.Failed,
                "Paddle Pro Price ID is not configured; refusing automatic license fulfillment.",
                null);
        }

        // Calculate eligible quantity from transaction line items.
        var (matchedQuantity, matchedPriceId) = ExtractEligibleQuantityAndPrice(data, settings.ProPriceId);
        if (matchedQuantity <= 0)
        {
            return (WebhookEventStatus.Ignored,
                $"Transaction {transactionId} contains no line items matching configured Pro Price ID '{settings.ProPriceId}'.",
                null);
        }

        var details = GetObject(data, "details");
        var totals = GetObject(details, "totals");
        var address = GetObject(data, "address");
        var billingDetails = GetObject(data, "billing_details");
        var customer = GetObject(data, "customer");

        var customerId = GetString(data, "customer_id");
        var invoiceNumber = GetString(data, "invoice_number");
        var currencyCode = (GetString(data, "currency_code")
                            ?? GetString(totals, "currency_code")
                            ?? "USD").ToUpperInvariant();
        var billingCountry = (GetString(address, "country_code")
                              ?? GetString(billingDetails, "country_code"))?.ToUpperInvariant();
        var customerLocale = OrderEmailService.NormalizeLocale(
            GetString(customData, "ui_locale")
            ?? GetString(customData, "locale")
            ?? GetString(customer, "locale"));
        var claimTokenHash = ComputeClaimTokenHash(GetString(customData, "claim_token"));

        var subtotalMinor = ParseMinorUnits(totals?["subtotal"]);
        var discountMinor = ParseMinorUnits(totals?["discount"]);
        var taxMinor = ParseMinorUnits(totals?["tax"]);
        var totalMinor = ParseMinorUnits(totals?["total"]);
        var feeMinor = ParseNullableMinorUnits(totals?["fee"]);
        var earningsMinor = ParseNullableMinorUnits(totals?["earnings"]);

        // Resolve customer email & verified buyer user BEFORE entering the order fulfillment lock.
        var customerEmail = GetString(customer, "email");
        if (string.IsNullOrWhiteSpace(customerEmail))
        {
            customerEmail = GetString(customData, "customer_email");
        }

        var payerEmail = ExtractPayerEmail(data);

        var customUserId = customData?["user_id"]?.Value<string>()?.Trim();
        var customUserBindToken = customData?["user_bind_token"]?.Value<string>()?.Trim();
        User? buyerUser = null;
        if (!string.IsNullOrWhiteSpace(customUserId))
        {
            if (VerifyUserBindToken(customUserId, customUserBindToken, settings.WebhookSecret))
            {
                buyerUser = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == customUserId, cancellationToken);
            }
            else
            {
                logger.LogWarning(
                    "Ignored unverified custom_data.user_id on Paddle transaction {TransactionId}; fulfilling as unbound guest order.",
                    transactionId);
            }
        }

        if ((string.IsNullOrWhiteSpace(customerEmail) || string.IsNullOrWhiteSpace(customerLocale)) &&
            !string.IsNullOrWhiteSpace(customerId))
        {
            var customerProfile = await paddleApiClient.GetCustomerAsync(settings, customerId, cancellationToken);
            if (string.IsNullOrWhiteSpace(customerEmail))
            {
                customerEmail = customerProfile?.Email;
            }

            if (string.IsNullOrWhiteSpace(customerLocale))
            {
                customerLocale = OrderEmailService.NormalizeLocale(customerProfile?.Locale);
            }
        }

        if (string.IsNullOrWhiteSpace(customerEmail) && !string.IsNullOrWhiteSpace(buyerUser?.Email))
        {
            customerEmail = buyerUser.Email;
        }

        // Layer 2 idempotency + concurrency lock: unique order per (Environment, Channel, ProviderTransactionId).
        CommerceOrder order;
        var shouldSendEmail = false;
        (CommerceOrderAlertSnapshot Snapshot, string ErrorDetail)? fulfillmentFailureAlert = null;
        WebhookEventStatus resultStatus;
        string resultNote;

        await OrderFulfillmentLock.WaitAsync(cancellationToken);
        try
        {
            var now = DateTime.UtcNow;
            var existingOrder = await db.CommerceOrders
                .FirstOrDefaultAsync(
                    o => o.Environment == settings.Environment &&
                         o.Channel == LicenseIssueChannel.Paddle &&
                         o.ProviderTransactionId == transactionId,
                    cancellationToken);

            if (existingOrder == null)
            {
                var candidate = new CommerceOrder
                {
                    Environment = settings.Environment,
                    Channel = LicenseIssueChannel.Paddle,
                    ChannelAccount = settings.ChannelAccountName,
                    SalesOfferCode = "GLOBAL_PADDLE_PRO_2",
                    SellerParty = "Paddle",
                    OurLegalEntity = "AIURSOFT LIMITED",
                    ProviderTransactionId = transactionId,
                    ProviderCustomerId = customerId,
                    ProviderPriceId = matchedPriceId,
                    ProviderInvoiceNumber = invoiceNumber,
                    ProductEdition = "anduinos-pro-2",
                    Quantity = matchedQuantity,
                    UserId = buyerUser?.Id,
                    CustomerEmail = customerEmail,
                    PayerEmail = payerEmail,
                    BillingCountry = billingCountry,
                    CustomerLocale = customerLocale,
                    CurrencyCode = currencyCode,
                    SubtotalMinor = subtotalMinor,
                    DiscountMinor = discountMinor,
                    TaxMinor = taxMinor,
                    TotalMinor = totalMinor,
                    FeeMinor = feeMinor,
                    EarningsMinor = earningsMinor,
                    Status = CommerceOrderStatus.Paid,
                    LastEventId = eventId,
                    ClaimTokenHash = claimTokenHash,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                    PaidAtUtc = now
                };
                db.CommerceOrders.Add(candidate);
                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                    order = candidate;
                }
                catch (DbUpdateException)
                {
                    // Multi-replica concurrent insert hit the unique index; detach and reload winner.
                    db.Entry(candidate).State = EntityState.Detached;
                    order = await db.CommerceOrders
                        .FirstAsync(
                            o => o.Environment == settings.Environment &&
                                 o.Channel == LicenseIssueChannel.Paddle &&
                                 o.ProviderTransactionId == transactionId,
                            cancellationToken);
                    ApplyOrderMetadataUpdate(order, eventId, customerId, matchedPriceId, claimTokenHash,
                        invoiceNumber, customerEmail, payerEmail, billingCountry, customerLocale, feeMinor, earningsMinor, buyerUser, now);
                }
            }
            else
            {
                order = existingOrder;
                ApplyOrderMetadataUpdate(order, eventId, customerId, matchedPriceId, claimTokenHash,
                    invoiceNumber, customerEmail, payerEmail, billingCountry, customerLocale, feeMinor, earningsMinor, buyerUser, now);
            }

            // FINANCIAL INVARIANT (MR !77): Canceled is a terminal Paddle transaction state alongside
            // Fulfilled, Refunded, and PartiallyRefunded. Never allow a stale or out-of-order
            // transaction.paid webhook to resurrect and fulfill an already-canceled or refunded order.
            if (order.Status is CommerceOrderStatus.Fulfilled
                or CommerceOrderStatus.Refunded
                or CommerceOrderStatus.PartiallyRefunded
                or CommerceOrderStatus.Canceled)
            {
                await db.SaveChangesAsync(cancellationToken);
                shouldSendEmail = order.Status == CommerceOrderStatus.Fulfilled &&
                                  !order.DeliveryEmailSentAtUtc.HasValue &&
                                  !string.IsNullOrWhiteSpace(order.CustomerEmail);
                resultStatus = WebhookEventStatus.Processed;
                resultNote = $"Order #{order.Id} ({transactionId}) is already in status '{order.Status}'; metadata refreshed without duplicate license issuance.";
            }
            else if (order.Quantity > MaxAutoFulfillQuantity)
            {
                order.Status = CommerceOrderStatus.FulfillmentFailed;
                order.FulfillmentError = $"Quantity {order.Quantity} exceeds automatic fulfillment safety cap ({MaxAutoFulfillQuantity}). Manual review required.";
                order.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                fulfillmentFailureAlert = (CommerceOrderAlertSnapshot.FromOrder(order), order.FulfillmentError);
                resultStatus = WebhookEventStatus.Processed;
                resultNote = order.FulfillmentError;
            }
            else
            {
                // Both signed-in and anonymous (guest) buyers are fulfilled immediately.
                // Guest buyers receive an unbound license code (OwnerUserId = null) with 1-year support starting immediately.
                var (fulfilled, note, _) = await FulfillOrderLicensesAsync(
                    order,
                    issuedByUserId: null,
                    remoteIp: remoteIp,
                    cancellationToken: cancellationToken);

                await db.SaveChangesAsync(cancellationToken);
                shouldSendEmail = fulfilled;
                if (!fulfilled)
                {
                    fulfillmentFailureAlert = (CommerceOrderAlertSnapshot.FromOrder(order), order.FulfillmentError ?? note);
                }

                resultStatus = fulfilled ? WebhookEventStatus.Processed : WebhookEventStatus.Failed;
                resultNote = note;
            }
        }
        finally
        {
            OrderFulfillmentLock.Release();
        }

        if (fulfillmentFailureAlert.HasValue)
        {
            EnqueueFulfillmentFailureAlert(
                fulfillmentFailureAlert.Value.Snapshot,
                fulfillmentFailureAlert.Value.ErrorDetail);
        }

        if (shouldSendEmail)
        {
            var emailNote = EnqueueFulfillmentEmail(order);
            if (!string.IsNullOrWhiteSpace(emailNote))
            {
                resultNote = $"{resultNote} {emailNote}";
            }
        }

        return (resultStatus, resultNote, order.Id);
    }

    private static void ApplyOrderMetadataUpdate(
        CommerceOrder order,
        string eventId,
        string? customerId,
        string? matchedPriceId,
        string? claimTokenHash,
        string? invoiceNumber,
        string? customerEmail,
        string? payerEmail,
        string? billingCountry,
        string? customerLocale,
        long? feeMinor,
        long? earningsMinor,
        User? buyerUser,
        DateTime now)
    {
        // Enrich fields that often arrive on transaction.completed after transaction.paid.
        order.ProviderCustomerId ??= customerId;
        order.ProviderPriceId ??= matchedPriceId;
        order.ClaimTokenHash ??= claimTokenHash;
        if (!string.IsNullOrWhiteSpace(invoiceNumber))
        {
            order.ProviderInvoiceNumber = invoiceNumber;
        }

        if (!string.IsNullOrWhiteSpace(customerEmail) && string.IsNullOrWhiteSpace(order.CustomerEmail))
        {
            order.CustomerEmail = customerEmail;
        }

        if (!string.IsNullOrWhiteSpace(payerEmail) && string.IsNullOrWhiteSpace(order.PayerEmail))
        {
            order.PayerEmail = payerEmail;
        }

        if (!string.IsNullOrWhiteSpace(billingCountry) && string.IsNullOrWhiteSpace(order.BillingCountry))
        {
            order.BillingCountry = billingCountry;
        }

        if (!string.IsNullOrWhiteSpace(customerLocale) && string.IsNullOrWhiteSpace(order.CustomerLocale))
        {
            order.CustomerLocale = customerLocale;
        }

        if (feeMinor.HasValue)
        {
            order.FeeMinor = feeMinor;
        }

        if (earningsMinor.HasValue)
        {
            order.EarningsMinor = earningsMinor;
        }

        if (string.IsNullOrWhiteSpace(order.UserId) && buyerUser != null)
        {
            order.UserId = buyerUser.Id;
        }

        order.PaidAtUtc ??= now;
        order.LastEventId = eventId;
        order.UpdatedAtUtc = now;
    }

    private string EnqueueFulfillmentEmail(CommerceOrder order)
    {
        if (order.DeliveryEmailSentAtUtc.HasValue || string.IsNullOrWhiteSpace(order.CustomerEmail))
        {
            return string.Empty;
        }

        if (!InFlightEmailOrders.TryAdd(order.Id, 0))
        {
            return "Delivery email already queued or in flight.";
        }

        var orderId = order.Id;
        var transactionId = order.ProviderTransactionId;
        var recipient = order.CustomerEmail;
        try
        {
            taskQueue.QueueWithDependency<PaddleWebhookService>(
                queueName: FulfillmentEmailQueueName,
                taskName: $"Send fulfillment email for order #{orderId} ({transactionId})",
                task: service => service.SendQueuedFulfillmentEmailAsync(orderId));
            return $"Delivery email queued for {recipient}.";
        }
        catch (Exception ex)
        {
            InFlightEmailOrders.TryRemove(orderId, out _);
            logger.LogWarning(
                ex,
                "Failed to enqueue fulfillment email task for CommerceOrder #{OrderId} ({TransactionId}).",
                orderId,
                transactionId);
            return "Failed to queue delivery email.";
        }
    }

    public async Task SendQueuedFulfillmentEmailAsync(int orderId)
    {
        try
        {
            var order = await db.CommerceOrders
                .FirstOrDefaultAsync(o => o.Id == orderId);
            if (order == null ||
                order.DeliveryEmailSentAtUtc.HasValue ||
                string.IsNullOrWhiteSpace(order.CustomerEmail) ||
                order.Status is not (CommerceOrderStatus.Fulfilled or CommerceOrderStatus.PartiallyRefunded))
            {
                return;
            }

            var codes = await db.LicenseCodes
                .AsNoTracking()
                .Where(c => c.CommerceOrderId == order.Id && c.Status == LicenseCodeStatus.Issued)
                .OrderBy(c => c.Id)
                .ToListAsync();
            if (codes.Count == 0)
            {
                return;
            }

            var emailResult = await orderEmailService.TrySendOrderFulfillmentEmailAsync(order, codes, CancellationToken.None);
            order.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();

            if (!emailResult.Sent &&
                order.Environment == CommerceEnvironment.Live &&
                commerceAlertService != null)
            {
                await commerceAlertService.TryNotifyEmailDeliveryFailedAsync(
                    CommerceOrderAlertSnapshot.FromOrder(order),
                    emailResult.ErrorMessage ?? "Unknown SMTP delivery failure.");
            }
        }
        finally
        {
            InFlightEmailOrders.TryRemove(orderId, out _);
        }
    }

    private void EnqueueRefundApologyEmail(int orderId, long refundedAmountMinor, string transactionId)
    {
        if (!RefundFeedbackEmailService.TryAcquireInFlight(orderId))
        {
            return;
        }

        try
        {
            taskQueue.QueueWithDependency<RefundFeedbackEmailService>(
                queueName: RefundApologyEmailQueueName,
                taskName: $"Send refund apology email for order #{orderId} ({transactionId})",
                task: service => service.SendQueuedRefundApologyEmailAsync(orderId, refundedAmountMinor));
        }
        catch (Exception ex)
        {
            RefundFeedbackEmailService.ReleaseInFlight(orderId);
            logger.LogWarning(
                ex,
                "Failed to enqueue refund apology email for CommerceOrder #{OrderId} ({TransactionId}).",
                orderId,
                transactionId);
        }
    }

    private void EnqueueFulfillmentFailureAlert(CommerceOrderAlertSnapshot snapshot, string errorDetail)
    {
        if (snapshot.Environment != CommerceEnvironment.Live)
        {
            return;
        }

        try
        {
            taskQueue.QueueWithDependency<CommerceAlertService>(
                queueName: CommerceAlertQueueName,
                taskName: $"AlertCenter fulfillment failure for order #{snapshot.OrderId} ({snapshot.ProviderTransactionId})",
                task: service => service.TryNotifyFulfillmentFailedAsync(snapshot, errorDetail));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to enqueue AlertCenter fulfillment-failure task for Live CommerceOrder #{OrderId} ({TransactionId}).",
                snapshot.OrderId,
                snapshot.ProviderTransactionId);
        }
    }

    private void EnqueueChargebackAlert(
        CommerceOrderAlertSnapshot snapshot,
        string adjustmentId,
        long adjustmentTotalMinor,
        int revokedCodeCount,
        string? reason = null)
    {
        if (snapshot.Environment != CommerceEnvironment.Live)
        {
            return;
        }

        try
        {
            taskQueue.QueueWithDependency<CommerceAlertService>(
                queueName: CommerceAlertQueueName,
                taskName: $"AlertCenter chargeback for order #{snapshot.OrderId} ({snapshot.ProviderTransactionId})",
                task: service => service.TryNotifyChargebackApprovedAsync(
                    snapshot,
                    adjustmentId,
                    adjustmentTotalMinor,
                    revokedCodeCount,
                    reason));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to enqueue AlertCenter chargeback task for Live CommerceOrder #{OrderId} ({TransactionId}).",
                snapshot.OrderId,
                snapshot.ProviderTransactionId);
        }
    }

    private void EnqueueRefundAlert(
        CommerceOrderAlertSnapshot snapshot,
        string adjustmentId,
        long adjustmentTotalMinor,
        bool isFullRefund,
        int revokedCodeCount,
        string? reason)
    {
        if (snapshot.Environment != CommerceEnvironment.Live)
        {
            return;
        }

        var scopeLabel = isFullRefund ? "full" : "partial";
        var riskLabel = CommerceAlertService.IsHighRiskRefundReason(reason) ? "high-risk " : string.Empty;
        try
        {
            taskQueue.QueueWithDependency<CommerceAlertService>(
                queueName: CommerceAlertQueueName,
                taskName: $"AlertCenter {riskLabel}{scopeLabel} refund for order #{snapshot.OrderId} ({snapshot.ProviderTransactionId}, {adjustmentId})",
                task: service => service.TryNotifyRefundApprovedAsync(
                    snapshot,
                    adjustmentId,
                    adjustmentTotalMinor,
                    isFullRefund,
                    revokedCodeCount,
                    reason));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to enqueue AlertCenter refund task for Live CommerceOrder #{OrderId} ({TransactionId}, {AdjustmentId}).",
                snapshot.OrderId,
                snapshot.ProviderTransactionId,
                adjustmentId);
        }
    }

    private async Task<string> TrySendFulfillmentEmailAndSaveAsync(
        CommerceOrder order,
        CancellationToken cancellationToken)
    {
        if (order.DeliveryEmailSentAtUtc.HasValue)
        {
            return string.Empty;
        }

        if (!InFlightEmailOrders.TryAdd(order.Id, 0))
        {
            return "Delivery email already in flight.";
        }

        try
        {
            var alreadySent = await db.CommerceOrders
                .AsNoTracking()
                .Where(o => o.Id == order.Id)
                .Select(o => o.DeliveryEmailSentAtUtc.HasValue)
                .FirstOrDefaultAsync(cancellationToken);
            if (alreadySent)
            {
                return string.Empty;
            }

            var codes = await db.LicenseCodes
                .AsNoTracking()
                .Where(c => c.CommerceOrderId == order.Id && c.Status == LicenseCodeStatus.Issued)
                .OrderBy(c => c.Id)
                .ToListAsync(cancellationToken);

            var emailResult = await orderEmailService.TrySendOrderFulfillmentEmailAsync(order, codes, cancellationToken);
            order.UpdatedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);

            return emailResult.Sent
                ? $"Delivery email sent to {order.CustomerEmail}."
                : $"Delivery email pending ({emailResult.ErrorMessage}).";
        }
        finally
        {
            InFlightEmailOrders.TryRemove(order.Id, out _);
        }
    }

    private async Task<(bool Success, string Note, int NewlyIssued)> FulfillOrderLicensesAsync(
        CommerceOrder order,
        string? issuedByUserId,
        string? remoteIp,
        CancellationToken cancellationToken)
    {
        var existingCount = await db.LicenseCodes
            .CountAsync(c => c.CommerceOrderId == order.Id, cancellationToken);

        var remainingToIssue = order.Quantity - existingCount;
        var newlyIssued = 0;

        if (remainingToIssue > 0)
        {
            var envPrefix = order.Environment == CommerceEnvironment.Sandbox ? "[Sandbox] " : string.Empty;
            var reason = $"{envPrefix}Paddle {order.SalesOfferCode} ({order.ProviderTransactionId})";

            try
            {
                for (var i = 0; i < remainingToIssue; i++)
                {
                    await licenseService.IssueNextCodeAsync(
                        channel: LicenseIssueChannel.Paddle,
                        issuedByUserId: issuedByUserId,
                        ownerUserId: order.UserId,
                        recipientNote: order.CustomerEmail,
                        externalOrderId: order.ProviderTransactionId,
                        issueReason: reason,
                        ipAddress: remoteIp,
                        commerceOrderId: order.Id,
                        cancellationToken: cancellationToken);
                    newlyIssued++;
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Fulfillment failed for CommerceOrder #{OrderId} ({TransactionId}).", order.Id, order.ProviderTransactionId);
                order.Status = CommerceOrderStatus.FulfillmentFailed;
                order.FulfillmentError = Truncate(ex.Message, 500);
                order.UpdatedAtUtc = DateTime.UtcNow;
                return (false, $"Fulfillment failed after issuing {newlyIssued} code(s): {ex.Message}", newlyIssued);
            }
        }

        var now = DateTime.UtcNow;
        order.Status = CommerceOrderStatus.Fulfilled;
        order.FulfillmentError = null;
        order.FulfilledAtUtc ??= now;
        order.UpdatedAtUtc = now;

        var ownerSummary = string.IsNullOrWhiteSpace(order.UserId)
            ? $"guest ({order.CustomerEmail ?? "anonymous"})"
            : $"user {order.UserId}";

        return (true,
            $"Order #{order.Id} ({order.ProviderTransactionId}) fulfilled with {existingCount + newlyIssued} license code(s) for {ownerSummary}.",
            newlyIssued);
    }

    private async Task<(WebhookEventStatus Status, string Note, int? OrderId)> HandleTransactionCanceledAsync(
        string eventId,
        JObject data,
        PaddleSettings settings,
        CancellationToken cancellationToken)
    {
        var transactionId = data["id"]?.Value<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(transactionId))
        {
            return (WebhookEventStatus.Ignored, "Canceled transaction missing data.id.", null);
        }

        await OrderFulfillmentLock.WaitAsync(cancellationToken);
        try
        {
            var order = await db.CommerceOrders.FirstOrDefaultAsync(
                o => o.Environment == settings.Environment &&
                     o.Channel == LicenseIssueChannel.Paddle &&
                     o.ProviderTransactionId == transactionId,
                cancellationToken);

            if (order == null)
            {
                return (WebhookEventStatus.Ignored, $"Transaction {transactionId} canceled before any paid order was created.", null);
            }

            if (order.Status == CommerceOrderStatus.Pending)
            {
                order.Status = CommerceOrderStatus.Canceled;
                order.LastEventId = eventId;
                order.UpdatedAtUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return (WebhookEventStatus.Processed, $"Pending order #{order.Id} marked as Canceled.", order.Id);
            }

            return (WebhookEventStatus.Ignored, $"Ignored cancel event for order #{order.Id} already in status '{order.Status}'.", order.Id);
        }
        finally
        {
            OrderFulfillmentLock.Release();
        }
    }

    private async Task<(WebhookEventStatus Status, string Note, int? OrderId)> HandleAdjustmentAsync(
        string eventId,
        JObject data,
        PaddleSettings settings,
        string? remoteIp,
        CancellationToken cancellationToken)
    {
        var adjustmentId = data["id"]?.Value<string>()?.Trim();
        var transactionId = data["transaction_id"]?.Value<string>()?.Trim();
        var action = data["action"]?.Value<string>()?.Trim().ToLowerInvariant();
        var status = data["status"]?.Value<string>()?.Trim().ToLowerInvariant();
        var adjustmentType = data["type"]?.Value<string>()?.Trim().ToLowerInvariant();
        var adjustmentReason = data["reason"]?.Value<string>()?.Trim();

        if (string.IsNullOrWhiteSpace(adjustmentId) || string.IsNullOrWhiteSpace(transactionId))
        {
            return (WebhookEventStatus.Failed, "Adjustment payload is missing id or transaction_id.", null);
        }

        if (action is not ("refund" or "chargeback"))
        {
            return (WebhookEventStatus.Ignored, $"Adjustment {adjustmentId} action '{action ?? "unknown"}' does not revoke commercial entitlements.", null);
        }

        if (!string.Equals(status, "approved", StringComparison.OrdinalIgnoreCase))
        {
            return (WebhookEventStatus.Ignored,
                $"Adjustment {adjustmentId} ({action}) is in status '{status ?? "unknown"}'; awaiting 'approved' status before modifying entitlements.",
                null);
        }

        // Serialize refund/chargeback mutations against concurrent transaction fulfillment/retry
        // so newly issued license codes can never slip past an approved refund sweep.
        (CommerceOrderAlertSnapshot Snapshot, string AdjustmentId, long AdjustmentTotalMinor, int RevokedCodes, string? Reason)? chargebackAlert = null;
        (CommerceOrderAlertSnapshot Snapshot, string AdjustmentId, long AdjustmentTotalMinor, bool IsFullRefund, int RevokedCodes, string? Reason)? refundAlert = null;
        (int OrderId, long RefundedAmountMinor, string TransactionId)? refundApologyEmail = null;
        (WebhookEventStatus Status, string Note, int? OrderId) adjustmentResult;

        await OrderFulfillmentLock.WaitAsync(cancellationToken);
        try
        {
            var order = await db.CommerceOrders
                .FirstOrDefaultAsync(
                    o => o.Environment == settings.Environment &&
                         o.Channel == LicenseIssueChannel.Paddle &&
                         o.ProviderTransactionId == transactionId,
                    cancellationToken);

            if (order == null)
            {
                return (WebhookEventStatus.Ignored,
                    $"No matching order found for refunded transaction {transactionId} in {settings.EnvironmentName}.",
                    null);
            }

            var orderLicenseCodes = await db.LicenseCodes
                .Where(c => c.CommerceOrderId == order.Id)
                .OrderBy(c => c.Id)
                .ToListAsync(cancellationToken);

            var adjustmentTotals = GetObject(data, "totals") ?? GetObject(GetObject(data, "details"), "totals");
            var adjustmentTotalMinor = Math.Abs(ParseMinorUnits(adjustmentTotals?["total"]));

            // FINANCIAL INVARIANT (MR !77): Do NOT rely solely on order.LastAdjustmentId for refund deduplication!
            // If an order has two partial refunds (adj_1 then adj_2) and Paddle later sends another
            // adjustment.updated for adj_1 under a new event_id, checking only LastAdjustmentId misses adj_1,
            // double-adds RefundedMinor, corrupts accounting totals, and can wrongfully cross TotalMinor and
            // revoke a paying customer's license. Always cross-check CommerceWebhookEvents for any earlier
            // Processed event with the same ProviderAdjustmentId.
            var isSameAdjustmentReplay =
                string.Equals(order.LastAdjustmentId, adjustmentId, StringComparison.Ordinal) ||
                await db.CommerceWebhookEvents.AnyAsync(
                    e => e.Environment == settings.Environment &&
                         e.Channel == LicenseIssueChannel.Paddle &&
                         e.ProviderTransactionId == transactionId &&
                         e.ProviderAdjustmentId == adjustmentId &&
                         e.Status == WebhookEventStatus.Processed &&
                         e.EventId != eventId,
                    cancellationToken);
            if (!isSameAdjustmentReplay && adjustmentTotalMinor > 0)
            {
                order.RefundedMinor += adjustmentTotalMinor;
            }

            var isFullRefundOrChargeback =
                string.Equals(action, "chargeback", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(adjustmentType, "full", StringComparison.OrdinalIgnoreCase) ||
                (order.TotalMinor > 0 && order.RefundedMinor >= order.TotalMinor);

            var now = DateTime.UtcNow;
            order.LastAdjustmentId = adjustmentId;
            order.LastEventId = eventId;
            order.UpdatedAtUtc = now;

            if (isFullRefundOrChargeback)
            {
                var revokedCodes = 0;
                var reason = $"Paddle {action} ({adjustmentId}) for transaction {transactionId}";
                foreach (var code in orderLicenseCodes)
                {
                    if (code.Status == LicenseCodeStatus.Issued)
                    {
                        code.Status = LicenseCodeStatus.Refunded;
                        code.RevokedAtUtc ??= now;
                        code.RevokedReason = Truncate(reason, 500);
                        revokedCodes++;

                        db.LicenseAuditLogs.Add(new LicenseAuditLog
                        {
                            LicenseCodeId = code.Id,
                            Action = "Refunded",
                            Detail = $"Commercial entitlements and support year revoked due to approved Paddle {action} ({adjustmentId}). Existing local files and encrypted disks are never affected.",
                            IpAddress = remoteIp,
                            CreatedAtUtc = now
                        });
                    }
                }

                order.Status = CommerceOrderStatus.Refunded;
                order.RefundedAtUtc ??= now;
                order.ClaimTokenHash = null;
                order.EmailClaimTokenHash = null;
                await db.SaveChangesAsync(cancellationToken);

                if (string.Equals(action, "chargeback", StringComparison.OrdinalIgnoreCase) &&
                    !isSameAdjustmentReplay)
                {
                    chargebackAlert = (
                        CommerceOrderAlertSnapshot.FromOrder(order, now),
                        adjustmentId,
                        adjustmentTotalMinor,
                        revokedCodes,
                        adjustmentReason);
                }
                else if (string.Equals(action, "refund", StringComparison.OrdinalIgnoreCase) &&
                         !isSameAdjustmentReplay)
                {
                    refundAlert = (
                        CommerceOrderAlertSnapshot.FromOrder(order, now),
                        adjustmentId,
                        adjustmentTotalMinor,
                        IsFullRefund: true,
                        RevokedCodes: revokedCodes,
                        Reason: adjustmentReason);

                    // Send a sincere, non-promotional refund apology email ONLY for real Live full refunds
                    // (never chargebacks, partial refunds, Sandbox orders, or fraud-flagged refunds).
                    if (order.Environment == CommerceEnvironment.Live &&
                        !order.RefundApologyEmailSentAtUtc.HasValue &&
                        !string.IsNullOrWhiteSpace(order.CustomerEmail) &&
                        !RefundFeedbackService.IsFraudRefundReason(adjustmentReason))
                    {
                        refundApologyEmail = (
                            order.Id,
                            adjustmentTotalMinor > 0 ? adjustmentTotalMinor : order.TotalMinor,
                            order.ProviderTransactionId);
                    }
                }

                adjustmentResult = (WebhookEventStatus.Processed,
                    $"Approved full {action} ({adjustmentId}) processed for order #{order.Id}: revoked {revokedCodes} license code(s).",
                    order.Id);
            }
            else
            {
                // Partial refund: preserve active license entitlements per commerce guidelines; record audit trail for review.
                if (order.Status != CommerceOrderStatus.Refunded)
                {
                    order.Status = CommerceOrderStatus.PartiallyRefunded;
                }

                if (!isSameAdjustmentReplay)
                {
                    foreach (var code in orderLicenseCodes)
                    {
                        db.LicenseAuditLogs.Add(new LicenseAuditLog
                        {
                            LicenseCodeId = code.Id,
                            Action = "PartialRefundRecorded",
                            Detail = $"Approved partial Paddle {action} ({adjustmentId}) for {CurrencyFormatter.FormatMinorAmount(adjustmentTotalMinor, order.CurrencyCode)} recorded. Commercial license entitlements preserved pending manual review.",
                            IpAddress = remoteIp,
                            CreatedAtUtc = now
                        });
                    }
                }

                await db.SaveChangesAsync(cancellationToken);

                if (string.Equals(action, "refund", StringComparison.OrdinalIgnoreCase) &&
                    !isSameAdjustmentReplay)
                {
                    refundAlert = (
                        CommerceOrderAlertSnapshot.FromOrder(order, now),
                        adjustmentId,
                        adjustmentTotalMinor,
                        IsFullRefund: false,
                        RevokedCodes: 0,
                        Reason: adjustmentReason);
                }

                adjustmentResult = (WebhookEventStatus.Processed,
                    $"Approved partial {action} ({adjustmentId}) recorded for order #{order.Id}; license entitlements preserved.",
                    order.Id);
            }
        }
        finally
        {
            OrderFulfillmentLock.Release();
        }

        if (chargebackAlert.HasValue)
        {
            EnqueueChargebackAlert(
                chargebackAlert.Value.Snapshot,
                chargebackAlert.Value.AdjustmentId,
                chargebackAlert.Value.AdjustmentTotalMinor,
                chargebackAlert.Value.RevokedCodes,
                chargebackAlert.Value.Reason);
        }

        if (refundAlert.HasValue)
        {
            EnqueueRefundAlert(
                refundAlert.Value.Snapshot,
                refundAlert.Value.AdjustmentId,
                refundAlert.Value.AdjustmentTotalMinor,
                refundAlert.Value.IsFullRefund,
                refundAlert.Value.RevokedCodes,
                refundAlert.Value.Reason);
        }

        if (refundApologyEmail.HasValue)
        {
            EnqueueRefundApologyEmail(
                refundApologyEmail.Value.OrderId,
                refundApologyEmail.Value.RefundedAmountMinor,
                refundApologyEmail.Value.TransactionId);
        }

        return adjustmentResult;
    }

    private static (int Quantity, string? PriceId) ExtractEligibleQuantityAndPrice(JObject data, string configuredProPriceId)
    {
        if (string.IsNullOrWhiteSpace(configuredProPriceId))
        {
            return (0, null);
        }

        if (data["items"] is not JArray items || items.Count == 0)
        {
            return (0, null);
        }

        // FINANCIAL INVARIANT (MR !77): Accumulate line-item quantities in 64-bit arithmetic and saturate
        // at int.MaxValue so malformed/hostile payloads with huge quantities can never wrap around 32-bit
        // signed int and silently bypass MaxAutoFulfillQuantity.
        long totalQty = 0;
        string? firstMatchedPrice = null;

        foreach (var token in items)
        {
            if (token is not JObject item)
            {
                continue;
            }

            var priceId = GetString(GetObject(item, "price"), "id")
                          ?? GetString(item, "price_id");
            var quantity = item["quantity"]?.Value<long?>() ?? 0L;
            if (quantity <= 0)
            {
                continue;
            }

            if (!string.Equals(priceId, configuredProPriceId, StringComparison.Ordinal))
            {
                continue;
            }

            totalQty = Math.Min(int.MaxValue, totalQty + Math.Min(int.MaxValue, quantity));
            firstMatchedPrice ??= priceId;
        }

        return ((int)totalQty, firstMatchedPrice);
    }

    public static string? ExtractPayerEmail(JObject data)
    {
        if (data["payments"] is not JArray payments || payments.Count == 0)
        {
            return null;
        }

        string? fallback = null;
        foreach (var token in payments)
        {
            if (token is not JObject payment)
            {
                continue;
            }

            var paypal = GetObject(GetObject(payment, "method_details"), "paypal");
            var email = GetString(paypal, "email");
            if (string.IsNullOrWhiteSpace(email) || email.Length > 256 || !email.Contains('@'))
            {
                continue;
            }

            var status = GetString(payment, "status");
            if (string.Equals(status, "captured", StringComparison.OrdinalIgnoreCase))
            {
                return email;
            }

            fallback ??= email;
        }

        return fallback;
    }

    private static string? ExtractTransactionId(string eventType, JObject data)
    {
        if (eventType.StartsWith("transaction.", StringComparison.OrdinalIgnoreCase))
        {
            return data["id"]?.Value<string>()?.Trim();
        }

        return data["transaction_id"]?.Value<string>()?.Trim();
    }

    private static JObject? GetObject(JToken? parent, string propertyName)
    {
        return (parent as JObject)?[propertyName] as JObject;
    }

    private static string? GetString(JToken? parent, string propertyName)
    {
        var token = (parent as JObject)?[propertyName];
        if (token is not JValue { Type: not JTokenType.Null })
        {
            return null;
        }

        var value = token.Value<string>()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static long ParseMinorUnits(JToken? token)
    {
        return ParseNullableMinorUnits(token) ?? 0L;
    }

    private static long? ParseNullableMinorUnits(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null)
        {
            return null;
        }

        if (token.Type == JTokenType.Integer)
        {
            return token.Value<long>();
        }

        var raw = token.Value<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static DateTime? ParseUtcDateTime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
        {
            return dto.UtcDateTime;
        }

        return null;
    }

    private static string Truncate(string input, int maxLength)
    {
        return input.Length <= maxLength ? input : input[..maxLength];
    }
}
