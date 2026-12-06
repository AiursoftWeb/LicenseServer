using System.Net;
using System.Text;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class PaddleBillingTests : TestBase
{
    private const string TestWebhookSecret = "pdl_ntfset_integration_secret_987654321";
    private const string TestApiKey = "pdl_sdbx_apikey_integration_secret_123456";
    private const string TestClientToken = "test_integration_client_token_abc";
    private const string TestProPriceId = "pri_01test_pro_29usd";

    protected override string[] ServerArguments =>
    [
        "GlobalSettings:Paddle_Enabled=True",
        "GlobalSettings:Paddle_Environment=Sandbox",
        $"GlobalSettings:Paddle_ClientToken={TestClientToken}",
        $"GlobalSettings:Paddle_ApiKey={TestApiKey}",
        $"GlobalSettings:Paddle_WebhookSecret={TestWebhookSecret}",
        $"GlobalSettings:Paddle_ProPriceId={TestProPriceId}"
    ];

    protected override async Task PrepareServerAsync(IHost server)
    {
        var poolService = server.Services.GetRequiredService<LicensePoolService>();
        await poolService.EnsurePoolInitializedAsync();
    }

    private async Task<HttpResponseMessage> PostSignedWebhookAsync(object payload, string? overrideSecret = null, long? overrideTimestamp = null)
    {
        var rawBody = JsonConvert.SerializeObject(payload);
        var ts = overrideTimestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = PaddleSignatureVerifier.ComputeSignatureHeader(rawBody, overrideSecret ?? TestWebhookSecret, ts);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/paddle");
        request.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
        request.Headers.Add("Paddle-Signature", signature);
        return await Http.SendAsync(request);
    }

    private static object BuildTransactionEvent(
        string eventId,
        string eventType,
        string transactionId,
        string txStatus,
        string? userId,
        string? email,
        string priceId = TestProPriceId,
        int quantity = 1,
        string environment = "Sandbox",
        string? invoiceNumber = null,
        string? fee = null,
        string? earnings = null)
    {
        return new
        {
            event_id = eventId,
            event_type = eventType,
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = $"ntf_{eventId}",
            data = new
            {
                id = transactionId,
                status = txStatus,
                customer_id = "ctm_01testcustomer",
                currency_code = "USD",
                invoice_number = invoiceNumber,
                custom_data = new
                {
                    user_id = userId,
                    customer_email = email,
                    environment
                },
                items = new[]
                {
                    new
                    {
                        quantity,
                        price = new
                        {
                            id = priceId,
                            product_id = "pro_01test_pro"
                        }
                    }
                },
                details = new
                {
                    totals = new
                    {
                        subtotal = (2900 * quantity).ToString(),
                        discount = "0",
                        tax = "0",
                        total = (2900 * quantity).ToString(),
                        fee,
                        earnings,
                        currency_code = "USD"
                    }
                },
                address = new
                {
                    country_code = "US"
                }
            }
        };
    }

    private static object BuildAdjustmentEvent(
        string eventId,
        string eventType,
        string adjustmentId,
        string transactionId,
        string action,
        string type,
        string status,
        long totalMinor)
    {
        return new
        {
            event_id = eventId,
            event_type = eventType,
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = $"ntf_{eventId}",
            data = new
            {
                id = adjustmentId,
                action,
                type,
                transaction_id = transactionId,
                status,
                currency_code = "USD",
                totals = new
                {
                    subtotal = totalMinor.ToString(),
                    tax = "0",
                    total = totalMinor.ToString(),
                    currency_code = "USD"
                }
            }
        };
    }

    [TestMethod]
    public async Task Webhook_RejectsInvalidSignatureAndReplay()
    {
        var payload = BuildTransactionEvent("evt_bad_sig", "transaction.paid", "txn_bad_sig", "paid", "uid", "a@b.com");

        var wrongSecretResp = await PostSignedWebhookAsync(payload, overrideSecret: "wrong_secret");
        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongSecretResp.StatusCode);

        var staleTs = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
        var replayResp = await PostSignedWebhookAsync(payload, overrideTimestamp: staleTs);
        Assert.AreEqual(HttpStatusCode.Unauthorized, replayResp.StatusCode);
    }

    [TestMethod]
    public async Task FullLifecycle_CheckoutIdempotencyRepeatPurchaseAndRefundRevocation()
    {
        var (email, _) = await RegisterAndLoginAsync();

        string buyerUserId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == email);
            buyerUserId = user.Id;
        }

        // 1. MyLicenses renders Sandbox banner + Buy button, never leaks API key or webhook secret.
        var myLicensesResp = await Http.GetAsync("/MyLicenses");
        Assert.AreEqual(HttpStatusCode.OK, myLicensesResp.StatusCode);
        var myLicensesHtml = await myLicensesResp.Content.ReadAsStringAsync();
        Assert.Contains(TestClientToken, myLicensesHtml);
        Assert.Contains(TestProPriceId, myLicensesHtml);
        Assert.Contains("Sandbox", myLicensesHtml);
        Assert.DoesNotContain(TestApiKey, myLicensesHtml);
        Assert.DoesNotContain(TestWebhookSecret, myLicensesHtml);

        // 2. Non-paid lifecycle events must never issue licenses.
        var createdResp = await PostSignedWebhookAsync(
            BuildTransactionEvent("evt_created_1", "transaction.created", "txn_life_1", "ready", buyerUserId, email));
        Assert.AreEqual(HttpStatusCode.OK, createdResp.StatusCode);

        var billedResp = await PostSignedWebhookAsync(
            BuildTransactionEvent("evt_billed_1", "transaction.billed", "txn_life_1", "billed", buyerUserId, email));
        Assert.AreEqual(HttpStatusCode.OK, billedResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(0, await db.LicenseCodes.CountAsync(c => c.OwnerUserId == buyerUserId));
            Assert.AreEqual(0, await db.CommerceOrders.CountAsync());
        }

        // 3. transaction.paid fulfills exactly 1 license code bound to buyerUserId.
        var paidPayload = BuildTransactionEvent("evt_paid_1", "transaction.paid", "txn_life_1", "paid", buyerUserId, email);
        var paidResp = await PostSignedWebhookAsync(paidPayload);
        Assert.AreEqual(HttpStatusCode.OK, paidResp.StatusCode);

        // 4. Duplicate event_id delivery is ignored idempotently.
        var dupResp = await PostSignedWebhookAsync(paidPayload);
        Assert.AreEqual(HttpStatusCode.OK, dupResp.StatusCode);
        var dupJson = JObject.Parse(await dupResp.Content.ReadAsStringAsync());
        Assert.IsTrue(dupJson["duplicate"]?.Value<bool>() ?? false);

        // 5. transaction.completed for the SAME txn_life_1 enriches invoice & earnings without double-issuing.
        var completedResp = await PostSignedWebhookAsync(
            BuildTransactionEvent(
                "evt_completed_1",
                "transaction.completed",
                "txn_life_1",
                "completed",
                buyerUserId,
                email,
                invoiceNumber: "INV-2026-0001",
                fee: "195",
                earnings: "2705"));
        Assert.AreEqual(HttpStatusCode.OK, completedResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == "txn_life_1");
            Assert.AreEqual(CommerceEnvironment.Sandbox, order.Environment);
            Assert.AreEqual("Paddle", order.SellerParty);
            Assert.AreEqual("AIURSOFT LIMITED", order.OurLegalEntity);
            Assert.AreEqual("paddle_hk_sandbox", order.ChannelAccount);
            Assert.AreEqual(CommerceOrderStatus.Fulfilled, order.Status);
            Assert.AreEqual(2900L, order.TotalMinor);
            Assert.AreEqual("INV-2026-0001", order.ProviderInvoiceNumber);
            Assert.AreEqual(195L, order.FeeMinor);
            Assert.AreEqual(2705L, order.EarningsMinor);
            Assert.HasCount(1, order.LicenseCodes);
            Assert.AreEqual(LicenseIssueChannel.Paddle, order.LicenseCodes.Single().Channel);
            Assert.AreEqual(buyerUserId, order.LicenseCodes.Single().OwnerUserId);
        }

        // 6. OrderStatus endpoint returns fulfilled for buyer.
        var statusResp = await Http.GetAsync("/MyLicenses/OrderStatus?transactionId=txn_life_1");
        Assert.AreEqual(HttpStatusCode.OK, statusResp.StatusCode);
        var statusJson = JObject.Parse(await statusResp.Content.ReadAsStringAsync());
        Assert.IsTrue(statusJson["found"]?.Value<bool>() ?? false);
        Assert.IsTrue(statusJson["fulfilled"]?.Value<bool>() ?? false);

        // 7. Repeat purchase by same account issues a 2nd license and extends unified support to ~2 years.
        var repeatResp = await PostSignedWebhookAsync(
            BuildTransactionEvent("evt_paid_2", "transaction.completed", "txn_life_2", "completed", buyerUserId, email));
        Assert.AreEqual(HttpStatusCode.OK, repeatResp.StatusCode);

        DateTime supportExpiryWithTwoLicenses;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var owned = await db.LicenseCodes.Where(c => c.OwnerUserId == buyerUserId).ToListAsync();
            Assert.HasCount(2, owned);
            var summary = LicenseManagementService.CalculateUnifiedSupportSummary(owned);
            Assert.IsTrue(summary.HasActiveSupport);
            Assert.AreEqual(2, summary.ActiveLicenseCount);
            Assert.IsNotNull(summary.SupportExpiresAtUtc);
            supportExpiryWithTwoLicenses = summary.SupportExpiresAtUtc.Value;
            Assert.IsGreaterThan(700, (supportExpiryWithTwoLicenses - DateTime.UtcNow).TotalDays);
        }

        // 8. Pending refund must NOT revoke entitlements.
        var pendingRefundResp = await PostSignedWebhookAsync(
            BuildAdjustmentEvent("evt_adj_pending", "adjustment.created", "adj_1", "txn_life_2", "refund", "full", "pending_approval", 2900));
        Assert.AreEqual(HttpStatusCode.OK, pendingRefundResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order2 = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == "txn_life_2");
            Assert.AreEqual(CommerceOrderStatus.Fulfilled, order2.Status);
            Assert.AreEqual(LicenseCodeStatus.Issued, order2.LicenseCodes.Single().Status);
        }

        // 9. Partial refund preserves active license and marks PartiallyRefunded.
        var partialRefundResp = await PostSignedWebhookAsync(
            BuildAdjustmentEvent("evt_adj_partial", "adjustment.updated", "adj_partial_1", "txn_life_1", "refund", "partial", "approved", 500));
        Assert.AreEqual(HttpStatusCode.OK, partialRefundResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order1 = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == "txn_life_1");
            Assert.AreEqual(CommerceOrderStatus.PartiallyRefunded, order1.Status);
            Assert.AreEqual(500L, order1.RefundedMinor);
            Assert.AreEqual(LicenseCodeStatus.Issued, order1.LicenseCodes.Single().Status);
        }

        // 10. Approved full refund on txn_life_2 revokes its license and rolls back support by 1 year.
        var fullRefundResp = await PostSignedWebhookAsync(
            BuildAdjustmentEvent("evt_adj_full", "adjustment.updated", "adj_1", "txn_life_2", "refund", "full", "approved", 2900));
        Assert.AreEqual(HttpStatusCode.OK, fullRefundResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order2 = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == "txn_life_2");
            Assert.AreEqual(CommerceOrderStatus.Refunded, order2.Status);
            Assert.AreEqual(LicenseCodeStatus.Refunded, order2.LicenseCodes.Single().Status);

            var owned = await db.LicenseCodes.Where(c => c.OwnerUserId == buyerUserId).ToListAsync();
            var summaryAfterRefund = LicenseManagementService.CalculateUnifiedSupportSummary(owned);
            Assert.IsTrue(summaryAfterRefund.HasActiveSupport);
            Assert.AreEqual(1, summaryAfterRefund.ActiveLicenseCount);
            Assert.IsLessThan(400, (summaryAfterRefund.SupportExpiresAtUtc!.Value - DateTime.UtcNow).TotalDays);
        }

        // 11. Payout settlement event must NEVER create an order.
        var payoutResp = await PostSignedWebhookAsync(new
        {
            event_id = "evt_payout_1",
            event_type = "payout.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_payout_1",
            data = new { id = "pay_01test", status = "paid" }
        });
        Assert.AreEqual(HttpStatusCode.OK, payoutResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(2, await db.CommerceOrders.CountAsync());
        }
    }

    [TestMethod]
    public async Task CrossEnvironmentMismatch_AndFailedFulfillmentRecovery_WorkCorrectly()
    {
        // 1. Live-tagged payload sent to Sandbox server must be rejected from fulfillment.
        var mismatchResp = await PostSignedWebhookAsync(
            BuildTransactionEvent("evt_env_mismatch", "transaction.completed", "txn_mismatch", "completed", "some-user", "x@y.com", environment: "Live"));
        Assert.AreEqual(HttpStatusCode.OK, mismatchResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.AreEqual(0, await db.CommerceOrders.CountAsync(o => o.ProviderTransactionId == "txn_mismatch"));
            var evt = await db.CommerceWebhookEvents.SingleAsync(e => e.EventId == "evt_env_mismatch");
            Assert.AreEqual(WebhookEventStatus.Failed, evt.Status);
        }

        // 2. Payment for an unregistered email records FulfillmentFailed without losing the payment.
        var lateEmail = $"late-buyer-{Guid.NewGuid():N}@aiursoft.com";
        var failedResp = await PostSignedWebhookAsync(
            BuildTransactionEvent("evt_late_buyer", "transaction.completed", "txn_late_1", "completed", userId: null, email: lateEmail));
        Assert.AreEqual(HttpStatusCode.OK, failedResp.StatusCode);

        int failedOrderId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order = await db.CommerceOrders.SingleAsync(o => o.ProviderTransactionId == "txn_late_1");
            Assert.AreEqual(CommerceOrderStatus.FulfillmentFailed, order.Status);
            Assert.IsNull(order.UserId);
            failedOrderId = order.Id;
        }

        // 3. Buyer later registers with the same email, and admin retries fulfillment in CommerceAdmin.
        var regResp = await PostForm("/Account/Register", new Dictionary<string, string>
        {
            { "Email", lateEmail },
            { "Password", "Test-Password-123" },
            { "ConfirmPassword", "Test-Password-123" }
        });
        Assert.AreEqual(HttpStatusCode.Found, regResp.StatusCode);

        // Regular user cannot access CommerceAdmin (redirected to /Error/Code403).
        var forbiddenResp = await Http.GetAsync("/CommerceAdmin");
        AssertRedirect(forbiddenResp, "/Error/Code403", exact: false);

        // Log in as admin and retry fulfillment.
        await LoginAsAdmin();
        var adminPageResp = await Http.GetAsync("/CommerceAdmin");
        Assert.AreEqual(HttpStatusCode.OK, adminPageResp.StatusCode);
        var adminHtml = await adminPageResp.Content.ReadAsStringAsync();
        Assert.Contains("txn_late_1", adminHtml);

        var retryResp = await PostForm(
            $"/CommerceAdmin/RetryFulfillment/{failedOrderId}",
            new Dictionary<string, string>(),
            tokenUrl: "/CommerceAdmin");
        AssertRedirect(retryResp, "/CommerceAdmin");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.Id == failedOrderId);
            Assert.AreEqual(CommerceOrderStatus.Fulfilled, order.Status);
            Assert.IsNotNull(order.UserId);
            Assert.HasCount(1, order.LicenseCodes);
            Assert.AreEqual(order.UserId, order.LicenseCodes.Single().OwnerUserId);
        }
    }
}
