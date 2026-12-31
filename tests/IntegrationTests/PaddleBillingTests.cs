using Aiursoft.Canon.TaskQueue;
using Aiursoft.LicenseServer.Configuration;
using System.Net;
using System.Text;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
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

    private async Task<HttpResponseMessage> PostGuestOrderStatusAsync(string csrfToken, string transactionId, string? claimToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/Buy/OrderStatus");
        request.Headers.Add("RequestVerificationToken", csrfToken);
        request.Content = new StringContent(
            JsonConvert.SerializeObject(new { transactionId, claimToken }),
            Encoding.UTF8,
            "application/json");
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
        string? earnings = null,
        string? claimToken = null,
        string? userBindToken = null,
        bool includeValidUserBindToken = true,
        string? uiLocale = null)
    {
        var effectiveBindToken = userBindToken ?? (includeValidUserBindToken && !string.IsNullOrWhiteSpace(userId)
            ? PaddleWebhookService.ComputeUserBindToken(userId, TestWebhookSecret)
            : null);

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
                    user_bind_token = effectiveBindToken,
                    customer_email = email,
                    environment,
                    claim_token = claimToken,
                    ui_locale = uiLocale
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
    public async Task SandboxCheckout_IsRestrictedToLicenseAdmins_AndNeverExposedToPublic()
    {
        // 1. Anonymous visitor in Sandbox mode must NOT receive Sandbox client token / price ID or poll OrderStatus.
        var anonBuyResp = await Http.GetAsync("/Buy");
        Assert.AreEqual(HttpStatusCode.OK, anonBuyResp.StatusCode);
        var anonBuyHtml = await anonBuyResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(TestClientToken, anonBuyHtml);
        Assert.DoesNotContain(TestProPriceId, anonBuyHtml);
        Assert.Contains("internal Sandbox verification", anonBuyHtml);

        var anonCsrf = await GetAntiCsrfToken("/Buy");
        var anonStatusResp = await PostGuestOrderStatusAsync(anonCsrf, "txn_any", "0123456789abcdef0123456789abcdef");
        Assert.AreEqual(HttpStatusCode.Forbidden, anonStatusResp.StatusCode);

        // 2. Regular signed-in user must also be blocked from Sandbox checkout on /Buy and /MyLicenses.
        await RegisterAndLoginAsync();
        var userMyLicensesResp = await Http.GetAsync("/MyLicenses");
        Assert.AreEqual(HttpStatusCode.OK, userMyLicensesResp.StatusCode);
        var userMyLicensesHtml = await userMyLicensesResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(TestClientToken, userMyLicensesHtml);
        Assert.DoesNotContain(TestProPriceId, userMyLicensesHtml);

        // 3. Authorized license admin receives Sandbox checkout config + HMAC user bind token, never secrets.
        await LoginAsAdmin();
        var adminBuyResp = await Http.GetAsync("/Buy");
        Assert.AreEqual(HttpStatusCode.OK, adminBuyResp.StatusCode);
        var adminBuyHtml = await adminBuyResp.Content.ReadAsStringAsync();
        Assert.Contains(TestClientToken, adminBuyHtml);
        Assert.Contains(TestProPriceId, adminBuyHtml);
        Assert.Contains("Test Guest Checkout (Unbound)", adminBuyHtml);
        Assert.DoesNotContain(TestApiKey, adminBuyHtml);
        Assert.DoesNotContain(TestWebhookSecret, adminBuyHtml);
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

        // 1. Admin /MyLicenses renders Sandbox banner + Buy button + user bind token, never leaks API key or webhook secret.
        await LoginAsAdmin();
        var adminMyLicensesResp = await Http.GetAsync("/MyLicenses");
        Assert.AreEqual(HttpStatusCode.OK, adminMyLicensesResp.StatusCode);
        var adminMyLicensesHtml = await adminMyLicensesResp.Content.ReadAsStringAsync();
        Assert.Contains(TestClientToken, adminMyLicensesHtml);
        Assert.Contains(TestProPriceId, adminMyLicensesHtml);
        Assert.Contains("data-paddle-user-bind-token", adminMyLicensesHtml);
        Assert.Contains("Sandbox", adminMyLicensesHtml);
        Assert.DoesNotContain(TestApiKey, adminMyLicensesHtml);
        Assert.DoesNotContain(TestWebhookSecret, adminMyLicensesHtml);

        // Switch back to buyer account for buyer lifecycle assertions.
        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/MyLicenses");
        await PostForm("/Account/Login", new Dictionary<string, string>
        {
            { "EmailOrUserName", email },
            { "Password", "Test-Password-123" }
        }, tokenUrl: "/Account/Login");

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

        // 3. transaction.paid with verified user_bind_token fulfills exactly 1 license code bound to buyerUserId.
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

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var owned = await db.LicenseCodes.Where(c => c.OwnerUserId == buyerUserId).ToListAsync();
            Assert.HasCount(2, owned);
            var summary = LicenseManagementService.CalculateUnifiedSupportSummary(owned);
            Assert.IsTrue(summary.HasActiveSupport);
            Assert.AreEqual(2, summary.ActiveLicenseCount);
            Assert.IsNotNull(summary.SupportExpiresAtUtc);
            Assert.IsGreaterThan(700, (summary.SupportExpiresAtUtc.Value - DateTime.UtcNow).TotalDays);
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
    public async Task ForgedUserId_AndAnonymousOrderWithExistingEmail_StayUnboundForManualRedeem()
    {
        var (existingEmail, _) = await RegisterAndLoginAsync();
        string existingUserId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            existingUserId = (await db.Users.SingleAsync(u => u.Email == existingEmail)).Id;
        }

        // 1. Forged custom_data.user_id without a valid HMAC user_bind_token must NOT bind to victim's account.
        var forgedResp = await PostSignedWebhookAsync(
            BuildTransactionEvent(
                "evt_forged_uid",
                "transaction.completed",
                "txn_forged_uid",
                "completed",
                userId: existingUserId,
                email: "attacker@example.com",
                includeValidUserBindToken: false));
        Assert.AreEqual(HttpStatusCode.OK, forgedResp.StatusCode);

        // 2. Anonymous guest checkout using an email that matches an existing account must remain unbound (gift-friendly).
        var guestGiftResp = await PostSignedWebhookAsync(
            BuildTransactionEvent(
                "evt_guest_gift",
                "transaction.completed",
                "txn_guest_gift",
                "completed",
                userId: null,
                email: existingEmail));
        Assert.AreEqual(HttpStatusCode.OK, guestGiftResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var forgedOrder = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == "txn_forged_uid");
            Assert.IsNull(forgedOrder.UserId);
            Assert.IsNull(forgedOrder.LicenseCodes.Single().OwnerUserId);

            var giftOrder = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == "txn_guest_gift");
            Assert.IsNull(giftOrder.UserId);
            Assert.AreEqual(existingEmail, giftOrder.CustomerEmail);
            Assert.IsNull(giftOrder.LicenseCodes.Single().OwnerUserId);
        }
    }

    [TestMethod]
    public async Task CrossEnvironmentMismatch_AndAdminRecoveryAndResendEmail_WorkCorrectly()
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

        // 2. Over-cap quantity (51 > 50) records FulfillmentFailed without losing the payment.
        var bulkEmail = $"bulk-buyer-{Guid.NewGuid():N}@aiursoft.com";
        var failedResp = await PostSignedWebhookAsync(
            BuildTransactionEvent("evt_bulk_cap", "transaction.completed", "txn_bulk_1", "completed", userId: null, email: bulkEmail, quantity: 51));
        Assert.AreEqual(HttpStatusCode.OK, failedResp.StatusCode);

        int failedOrderId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order = await db.CommerceOrders.SingleAsync(o => o.ProviderTransactionId == "txn_bulk_1");
            Assert.AreEqual(CommerceOrderStatus.FulfillmentFailed, order.Status);
            failedOrderId = order.Id;
            // Lower quantity to 2 after manual review so admin retry can fulfill it cleanly.
            order.Quantity = 2;
            await db.SaveChangesAsync();
        }

        // Regular user cannot access CommerceAdmin (redirected to /Error/Code403).
        await RegisterAndLoginAsync();
        var forbiddenResp = await Http.GetAsync("/CommerceAdmin");
        AssertRedirect(forbiddenResp, "/Error/Code403", exact: false);

        // Log in as admin, inspect CommerceAdmin, retry fulfillment, and trigger ResendEmail.
        await LoginAsAdmin();
        var adminPageResp = await Http.GetAsync("/CommerceAdmin");
        Assert.AreEqual(HttpStatusCode.OK, adminPageResp.StatusCode);
        var adminHtml = await adminPageResp.Content.ReadAsStringAsync();
        Assert.Contains("txn_bulk_1", adminHtml);
        Assert.Contains("Guest Checkout", adminHtml);

        var retryResp = await PostForm(
            $"/CommerceAdmin/RetryFulfillment/{failedOrderId}",
            new Dictionary<string, string>(),
            tokenUrl: "/CommerceAdmin");
        AssertRedirect(retryResp, "/CommerceAdmin");

        List<int> issuedLicenseIds;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.Id == failedOrderId);
            Assert.AreEqual(CommerceOrderStatus.Fulfilled, order.Status);
            Assert.HasCount(2, order.LicenseCodes);
            Assert.IsTrue(order.LicenseCodes.All(c => c.OwnerUserId == null));
            issuedLicenseIds = order.LicenseCodes.Select(c => c.Id).ToList();
        }

        // Verify CommerceAdmin renders all linked license codes loaded via indexed CommerceOrderId lookup.
        var fulfilledAdminPageResp = await Http.GetAsync("/CommerceAdmin");
        Assert.AreEqual(HttpStatusCode.OK, fulfilledAdminPageResp.StatusCode);
        var fulfilledAdminHtml = await fulfilledAdminPageResp.Content.ReadAsStringAsync();
        foreach (var licenseId in issuedLicenseIds)
        {
            Assert.Contains($"/Licenses/Details/{licenseId}", fulfilledAdminHtml);
        }

        // ResendEmail gracefully handles unconfigured SMTP in tests and redirects cleanly back to CommerceAdmin.
        var resendResp = await PostForm(
            $"/CommerceAdmin/ResendEmail/{failedOrderId}",
            new Dictionary<string, string>(),
            tokenUrl: "/CommerceAdmin");
        AssertRedirect(resendResp, "/CommerceAdmin");
    }

    [TestMethod]
    public async Task ConcurrentIssueNextCode_AlwaysIssuesDistinctCodes()
    {
        var issueTasks = Enumerable.Range(0, 8).Select(async i =>
        {
            using var scope = Server!.Services.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var code = await svc.IssueNextCodeAsync(
                channel: LicenseIssueChannel.Paddle,
                issuedByUserId: null,
                externalOrderId: $"txn_concurrent_{i}");
            return code.Code;
        }).ToArray();

        var issuedCodes = await Task.WhenAll(issueTasks);
        Assert.AreEqual(8, issuedCodes.Distinct().Count());
    }
}

[TestClass]
public class PaddleLiveCheckoutTests : TestBase
{
    private const string LiveWebhookSecret = "pdl_ntfset_live_secret_987654321";
    private const string LiveApiKey = "pdl_live_apikey_secret_123456";
    private const string LiveClientToken = "live_integration_client_token_xyz";
    private const string LiveProPriceId = "pri_01live_pro_29usd";

    protected override string[] ServerArguments =>
    [
        "GlobalSettings:Paddle_Enabled=True",
        "GlobalSettings:Paddle_Environment=Live",
        $"GlobalSettings:Paddle_ClientToken={LiveClientToken}",
        $"GlobalSettings:Paddle_ApiKey={LiveApiKey}",
        $"GlobalSettings:Paddle_WebhookSecret={LiveWebhookSecret}",
        $"GlobalSettings:Paddle_ProPriceId={LiveProPriceId}"
    ];

    protected override async Task PrepareServerAsync(IHost server)
    {
        var poolService = server.Services.GetRequiredService<LicensePoolService>();
        await poolService.EnsurePoolInitializedAsync();
    }

    private async Task<HttpResponseMessage> PostSignedLiveWebhookAsync(object payload)
    {
        var rawBody = JsonConvert.SerializeObject(payload);
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = PaddleSignatureVerifier.ComputeSignatureHeader(rawBody, LiveWebhookSecret, ts);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/paddle");
        request.Content = new StringContent(rawBody, Encoding.UTF8, "application/json");
        request.Headers.Add("Paddle-Signature", signature);
        return await Http.SendAsync(request);
    }

    private async Task<HttpResponseMessage> PostGuestOrderStatusAsync(string csrfToken, string transactionId, string? claimToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/Buy/OrderStatus");
        request.Headers.Add("RequestVerificationToken", csrfToken);
        request.Content = new StringContent(
            JsonConvert.SerializeObject(new { transactionId, claimToken }),
            Encoding.UTF8,
            "application/json");
        return await Http.SendAsync(request);
    }

    [TestMethod]
    public async Task LiveGuestCheckout_AnonymousBuyImmediateRevealOptionalRedeemAndRefund_WorksEndToEnd()
    {
        // 1. In Live mode, anonymous visitor accesses /Buy without signing in and gets checkout config without leaking secrets.
        var buyResp = await Http.GetAsync("/Buy");
        Assert.AreEqual(HttpStatusCode.OK, buyResp.StatusCode);
        var buyHtml = await buyResp.Content.ReadAsStringAsync();
        Assert.Contains(LiveClientToken, buyHtml);
        Assert.Contains(LiveProPriceId, buyHtml);
        Assert.Contains("buy without an account", buyHtml);
        Assert.Contains("<!--email_off--><a href=\"mailto:support@aiursoft.com", buyHtml);
        Assert.Contains("Sign in first", buyHtml);
        Assert.Contains("returnUrl=%2FBuy", buyHtml);
        Assert.Contains("https://www.anduinos.com/pro", buyHtml);
        Assert.Contains("Already have a code? Sign in & Link", buyHtml);
        Assert.Contains("/MyLicenses?redeem=true", buyHtml);
        Assert.Contains("data-paddle-benefits-url=\"/Benefits\"", buyHtml);
        Assert.DoesNotContain("paddleClearLocalHintBtn", buyHtml);
        Assert.DoesNotContain("paddleDeliveryResult", buyHtml);
        Assert.Contains("paddleFulfillmentRetryBtn", buyHtml);
        Assert.Contains("data-i18n-polling-with-email", buyHtml);
        Assert.DoesNotContain(LiveApiKey, buyHtml);
        Assert.DoesNotContain(LiveWebhookSecret, buyHtml);

        var benefitsResp = await Http.GetAsync("/Benefits");
        Assert.AreEqual(HttpStatusCode.OK, benefitsResp.StatusCode);
        var benefitsHtml = await benefitsResp.Content.ReadAsStringAsync();
        Assert.Contains("benefitsDeliveryConfig", benefitsHtml);
        Assert.Contains("benefitsDeliveryCard", benefitsHtml);
        Assert.Contains("data-i18n-manage-guest", benefitsHtml);
        Assert.Contains("data-i18n-copy-code", benefitsHtml);
        Assert.DoesNotContain("paddleClearLocalHintBtn", benefitsHtml);

        var csrfToken = await GetAntiCsrfToken("/Buy");

        // 2. Guest completes Live Paddle checkout with NO user_id + random claim_token.
        var guestEmail = $"guest-live-{Guid.NewGuid():N}@example.com";
        var claimToken = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var guestPaidResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = "evt_live_guest_1",
            event_type = "transaction.completed",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_live_guest_1",
            data = new
            {
                id = "txn_live_guest_1",
                status = "completed",
                customer_id = "ctm_01liveguest",
                currency_code = "USD",
                invoice_number = "INV-LIVE-001",
                custom_data = new
                {
                    customer_email = guestEmail,
                    environment = "Live",
                    claim_token = claimToken
                },
                items = new[]
                {
                    new
                    {
                        quantity = 1,
                        price = new { id = LiveProPriceId, product_id = "pro_01live" }
                    }
                },
                details = new
                {
                    totals = new
                    {
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900",
                        currency_code = "USD"
                    }
                },
                address = new { country_code = "US" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, guestPaidResp.StatusCode);

        string issuedDisplayCode;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == "txn_live_guest_1");
            Assert.AreEqual(CommerceEnvironment.Live, order.Environment);
            Assert.AreEqual(CommerceOrderStatus.Fulfilled, order.Status);
            Assert.IsNull(order.UserId);
            Assert.AreEqual(guestEmail, order.CustomerEmail);
            Assert.HasCount(1, order.LicenseCodes);

            var license = order.LicenseCodes.Single();
            Assert.IsNull(license.OwnerUserId);
            Assert.IsNotNull(license.SupportExpiresAtUtc);
            issuedDisplayCode = LicenseCodeFormatter.FormatDisplay(license.Code);
        }

        // 3. Wrong claim_token returns hidden pending response.
        var wrongClaimResp = await PostGuestOrderStatusAsync(csrfToken, "txn_live_guest_1", "wrong-claim-token-that-is-long-enough-123456");
        Assert.AreEqual(HttpStatusCode.OK, wrongClaimResp.StatusCode);
        var wrongClaimJson = JObject.Parse(await wrongClaimResp.Content.ReadAsStringAsync());
        Assert.IsFalse(wrongClaimJson["found"]?.Value<bool>() ?? true);
        Assert.IsEmpty(wrongClaimJson["codes"] as JArray ?? new JArray());

        // 4. Matching claim_token immediately reveals the activation code to the guest browser.
        var validClaimResp = await PostGuestOrderStatusAsync(csrfToken, "txn_live_guest_1", claimToken);
        Assert.AreEqual(HttpStatusCode.OK, validClaimResp.StatusCode);
        var validClaimJson = JObject.Parse(await validClaimResp.Content.ReadAsStringAsync());
        Assert.IsTrue(validClaimJson["found"]?.Value<bool>() ?? false);
        Assert.IsTrue(validClaimJson["fulfilled"]?.Value<bool>() ?? false);
        Assert.IsFalse(validClaimJson["boundToAccount"]?.Value<bool>() ?? true);
        Assert.AreEqual(issuedDisplayCode, validClaimJson["codes"]?[0]?.Value<string>());

        // 5. Guest optionally signs up, sees the redesigned 0-license empty state with ?redeem=true auto-open, and links the code.
        var (registeredEmail, _) = await RegisterAndLoginAsync();
        var emptyResp = await Http.GetAsync("/MyLicenses?redeem=true");
        Assert.AreEqual(HttpStatusCode.OK, emptyResp.StatusCode);
        var emptyHtml = await emptyResp.Content.ReadAsStringAsync();
        Assert.Contains("data-lp-auto-open=\"true\"", emptyHtml);
        Assert.Contains("No Licenses Linked to This Account Yet", emptyHtml);
        Assert.Contains("Guest purchases are not linked automatically", emptyHtml);
        Assert.Contains("/MySupport/CreateBilling", emptyHtml);
        Assert.Contains("will not consume a device slot", emptyHtml);
        var emptyCalloutIdx = emptyHtml.IndexOf("lp-empty-callout", StringComparison.Ordinal);
        Assert.IsGreaterThan(0, emptyCalloutIdx);
        var linkCtaIdx = emptyHtml.IndexOf("Link Existing Activation Code", emptyCalloutIdx, StringComparison.Ordinal);
        var buyCtaIdx = emptyHtml.IndexOf("Buy AnduinOS 2 Pro ($29)", emptyCalloutIdx, StringComparison.Ordinal);
        Assert.IsGreaterThan(emptyCalloutIdx, linkCtaIdx);
        Assert.IsGreaterThan(linkCtaIdx, buyCtaIdx);
        var buyBtnClassIdx = emptyHtml.IndexOf("btn-outline-success", emptyCalloutIdx, StringComparison.Ordinal);
        Assert.IsGreaterThan(emptyCalloutIdx, buyBtnClassIdx);
        Assert.IsLessThan(buyCtaIdx, buyBtnClassIdx);

        var redeemResp = await PostForm(
            "/MyLicenses/Redeem",
            new Dictionary<string, string> { { "redeemCodeInput", issuedDisplayCode } },
            tokenUrl: "/MyLicenses");
        AssertRedirect(redeemResp, "/MyLicenses");

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == registeredEmail);
            var license = await db.LicenseCodes.SingleAsync(c => c.ExternalOrderId == "txn_live_guest_1");
            Assert.AreEqual(user.Id, license.OwnerUserId);
        }

        // 6. Full refund revokes the guest's license even after Redeem.
        var refundResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = "evt_live_guest_refund",
            event_type = "adjustment.updated",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_live_guest_refund",
            data = new
            {
                id = "adj_live_guest_1",
                action = "refund",
                type = "full",
                transaction_id = "txn_live_guest_1",
                status = "approved",
                currency_code = "USD",
                totals = new { subtotal = "2900", tax = "0", total = "2900", currency_code = "USD" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, refundResp.StatusCode);

        var postRefundCsrf = await GetAntiCsrfToken("/Buy");
        var postRefundStatus = await PostGuestOrderStatusAsync(postRefundCsrf, "txn_live_guest_1", claimToken);
        Assert.AreEqual(HttpStatusCode.OK, postRefundStatus.StatusCode);
        var postRefundJson = JObject.Parse(await postRefundStatus.Content.ReadAsStringAsync());
        Assert.AreEqual("Refunded", postRefundJson["status"]?.Value<string>());
        Assert.IsEmpty(postRefundJson["codes"] as JArray ?? new JArray());
    }

    [TestMethod]
    public async Task ConcurrentPaidAndCompletedWebhooks_ShouldIssueExactlyOneLicenseWithoutError()
    {
        const string txId = "txn_live_concurrent_race_1";
        var paidTask = PostSignedLiveWebhookAsync(new
        {
            event_id = "evt_live_race_paid",
            event_type = "transaction.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_live_race_paid",
            data = new
            {
                id = txId,
                status = "paid",
                customer_id = "ctm_live_race",
                currency_code = "USD",
                custom_data = new { environment = "Live" },
                customer = new { email = "race@example.com" },
                items = new[]
                {
                    new
                    {
                        quantity = 1,
                        price = new { id = LiveProPriceId, product_id = "pro_01live" }
                    }
                },
                details = new
                {
                    totals = new
                    {
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900",
                        currency_code = "USD"
                    }
                }
            }
        });

        var completedTask = PostSignedLiveWebhookAsync(new
        {
            event_id = "evt_live_race_completed",
            event_type = "transaction.completed",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_live_race_completed",
            data = new
            {
                id = txId,
                status = "completed",
                customer_id = "ctm_live_race",
                invoice_number = "INV-RACE-001",
                currency_code = "USD",
                custom_data = new { environment = "Live" },
                customer = new { email = "race@example.com" },
                items = new[]
                {
                    new
                    {
                        quantity = 1,
                        price = new { id = LiveProPriceId, product_id = "pro_01live" }
                    }
                },
                details = new
                {
                    totals = new
                    {
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900",
                        currency_code = "USD"
                    }
                }
            }
        });

        var responses = await Task.WhenAll(paidTask, completedTask);
        Assert.AreEqual(HttpStatusCode.OK, responses[0].StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, responses[1].StatusCode);

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var orders = await db.CommerceOrders
            .Include(o => o.LicenseCodes)
            .Where(o => o.ProviderTransactionId == txId)
            .ToListAsync();
        Assert.HasCount(1, orders);
        Assert.AreEqual(CommerceOrderStatus.Fulfilled, orders[0].Status);
        Assert.HasCount(1, orders[0].LicenseCodes);
    }

    [TestMethod]
    public async Task BuyPage_ZhCnCulture_RendersLocalizedCheckoutFeedbackAndRetryButton()
    {
        var setResp = await Http.PostAsync("/Culture/Set", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["culture"] = "zh-CN",
            ["returnUrl"] = "/Buy"
        }));
        Assert.AreEqual(HttpStatusCode.Found, setResp.StatusCode);
        var resp = await Http.GetAsync("/Buy");
        Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
        var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());

        Assert.Contains("lang=\"zh-CN\"", html);
        Assert.Contains("购买 AnduinOS 2 Pro", html);
        Assert.Contains("pro-buy-shell", html);
        Assert.Contains("pro-buy-checkout-panel", html);
        Assert.Contains("pro-buy-faq", html);
        Assert.Contains("pro-buy-faq-item", html);
        Assert.Contains("paddleFulfillmentRetryBtn", html);
        Assert.Contains("data-i18n-polling-with-email", html);
        Assert.Contains("data-i18n-timeout-with-email", html);

        // Verify the compiled zh-CN satellite resource bundle resolves the localized checkout feedback strings.
        using var scope = Server!.Services.CreateScope();
        var localizerFactory = scope.ServiceProvider.GetRequiredService<IStringLocalizerFactory>();
        var buyLocalizer = localizerFactory.Create("Views.Buy.Index", typeof(Startup).Assembly.GetName().Name!);
        var originalUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("zh-CN");
            var polling = buyLocalizer["Payment received (__TX__). Issuing your activation code and emailing a copy to __EMAIL__. Refreshing or closing this page will not lose your code."];
            var emailSent = buyLocalizer["A copy has also been emailed to __EMAIL__."];
            var retry = buyLocalizer["Check Again"];
            Assert.IsFalse(polling.ResourceNotFound);
            Assert.Contains("刷新或关闭页面不会丢失", polling.Value);
            Assert.Contains("激活码已同步发送至 __EMAIL__", emailSent.Value);
            Assert.AreEqual("立即重试查询", retry.Value);
            var faqHeader = buyLocalizer["Before you buy"];
            var faqActivation = buyLocalizer["Does activation require internet? What if I reinstall or switch computers?"];
            Assert.IsFalse(faqHeader.ResourceNotFound);
            Assert.AreEqual("结账前常见疑问", faqHeader.Value);
            Assert.IsFalse(faqActivation.ResourceNotFound);
            Assert.Contains("激活需要联网吗", faqActivation.Value);
            var mobileWeChatHint = buyLocalizer["Want to use WeChat Pay? Please open this page on a PC browser."];
            Assert.IsFalse(mobileWeChatHint.ResourceNotFound);
            Assert.AreEqual("如需使用微信支付，请在电脑浏览器中打开本页面。", mobileWeChatHint.Value);

            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("zh-TW");
            var twHint = buyLocalizer["Want to use WeChat Pay? Please open this page on a PC browser."];
            Assert.IsFalse(twHint.ResourceNotFound);
            Assert.AreEqual("如需使用微信支付，請在電腦瀏覽器中開啟本頁面。", twHint.Value);

            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("zh-HK");
            var hkHint = buyLocalizer["Want to use WeChat Pay? Please open this page on a PC browser."];
            Assert.IsFalse(hkHint.ResourceNotFound);
            Assert.AreEqual("如需使用微信支付，請在電腦瀏覽器中開啟本頁面。", hkHint.Value);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [TestMethod]
    public async Task TrySyncTransactionFromApi_WhenWebhookMissed_FulfillsOnceAndStaysIdempotentWithLaterWebhook()
    {
        var txId = $"txn_apisync_{Guid.NewGuid():N}"[..30];
        var claimToken = $"{Guid.NewGuid():N}{Guid.NewGuid():N}";
        var buyerEmail = $"pull-fallback-{Guid.NewGuid():N}@example.com";

        Assert.IsTrue(PaddleWebhookService.IsValidPaddleTransactionId(txId));
        Assert.IsFalse(PaddleWebhookService.IsValidPaddleTransactionId("not_a_paddle_tx"));
        Assert.IsFalse(PaddleWebhookService.IsValidPaddleTransactionId("txn_short"));
        Assert.IsFalse(PaddleWebhookService.IsValidPaddleTransactionId("txn_invalid/path?x=1"));

        var txPayload = JObject.FromObject(new
        {
            id = txId,
            status = "completed",
            customer_id = "ctm_api_sync_1",
            invoice_number = "INV-APISYNC-001",
            currency_code = "USD",
            custom_data = new
            {
                environment = "Live",
                claim_token = claimToken
            },
            customer = new { email = buyerEmail },
            items = new[]
            {
                new
                {
                    quantity = 1,
                    price = new { id = LiveProPriceId, product_id = "pro_01live" }
                }
            },
            details = new
            {
                totals = new
                {
                    subtotal = "2900",
                    discount = "0",
                    tax = "0",
                    total = "2900",
                    currency_code = "USD"
                }
            }
        });

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var orderEmailService = scope.ServiceProvider.GetRequiredService<OrderEmailService>();
            var taskQueue = scope.ServiceProvider.GetRequiredService<ServiceTaskQueue>();
            var logger = scope.ServiceProvider.GetRequiredService<ILogger<PaddleWebhookService>>();
            var settingsProvider = scope.ServiceProvider.GetRequiredService<IPaddleSettingsProvider>();
            var settings = await settingsProvider.GetAsync();

            var stubApiClient = new StubPaddleApiClient(txPayload);
            var syncService = new PaddleWebhookService(db, licenseService, stubApiClient, orderEmailService, taskQueue, logger);

            var synced = await syncService.TrySyncTransactionFromApiAsync(txId, settings, "127.0.0.1");
            Assert.IsTrue(synced);
            Assert.AreEqual(1, stubApiClient.TransactionLookupCount);

            // Second call within cooldown must not hammer upstream Paddle API.
            var cooledDown = await syncService.TrySyncTransactionFromApiAsync(txId, settings, "127.0.0.1");
            Assert.IsFalse(cooledDown);
            Assert.AreEqual(1, stubApiClient.TransactionLookupCount);
        }

        // Guest OrderStatus returns the issued code & customerEmail immediately with valid claim token.
        var csrfToken = await GetAntiCsrfToken("/Buy");
        var statusResp = await PostGuestOrderStatusAsync(csrfToken, txId, claimToken);
        Assert.AreEqual(HttpStatusCode.OK, statusResp.StatusCode);
        var statusJson = JObject.Parse(await statusResp.Content.ReadAsStringAsync());
        Assert.IsTrue(statusJson["found"]?.Value<bool>() ?? false);
        Assert.IsTrue(statusJson["fulfilled"]?.Value<bool>() ?? false);
        Assert.AreEqual(buyerEmail, statusJson["customerEmail"]?.Value<string>());
        Assert.AreEqual(1, (statusJson["codes"] as JArray)?.Count);

        // Wrong claim token must still be denied identically.
        var badClaimResp = await PostGuestOrderStatusAsync(csrfToken, txId, "wrong-claim-token-that-is-long-enough-123456");
        Assert.AreEqual(HttpStatusCode.OK, badClaimResp.StatusCode);
        var badClaimJson = JObject.Parse(await badClaimResp.Content.ReadAsStringAsync());
        Assert.IsFalse(badClaimJson["found"]?.Value<bool>() ?? true);

        // Late-arriving webhook for the same transaction must remain strictly idempotent (still 1 order, 1 code).
        var lateWebhookResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_late_{Guid.NewGuid():N}",
            event_type = "transaction.completed",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_late_1",
            data = txPayload
        });
        Assert.AreEqual(HttpStatusCode.OK, lateWebhookResp.StatusCode);

        using (var verifyScope = Server!.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var orders = await db.CommerceOrders
                .Include(o => o.LicenseCodes)
                .Where(o => o.ProviderTransactionId == txId)
                .ToListAsync();
            Assert.HasCount(1, orders);
            Assert.AreEqual(CommerceOrderStatus.Fulfilled, orders[0].Status);
            Assert.HasCount(1, orders[0].LicenseCodes);
            Assert.AreEqual(buyerEmail, orders[0].CustomerEmail);
        }
    }

    [TestMethod]
    public async Task PaddleWebhook_WhenOptionalObjectsAreJsonNull_FulfillsCleanlyAndBuyPageVersionsAssets()
    {
        var buyResponse = await Http.GetAsync("/Buy");
        Assert.AreEqual(HttpStatusCode.OK, buyResponse.StatusCode);
        var buyHtml = await buyResponse.Content.ReadAsStringAsync();
        Assert.IsTrue(
            buyHtml.Contains("/styles/license-portal.css?v=", StringComparison.Ordinal),
            "Buy page must append a version hash to license-portal.css so browsers and CDNs cannot serve stale CSS.");
        var checkoutJsResp = await Http.GetAsync("/scripts/paddle-checkout.js");
        Assert.AreEqual(HttpStatusCode.OK, checkoutJsResp.StatusCode);
        var checkoutJs = await checkoutJsResp.Content.ReadAsStringAsync();
        Assert.IsTrue(
            checkoutJs.Contains("options.customer = { email: config.email };", StringComparison.Ordinal),
            "Paddle.Checkout.open requires lowercase customer.email; uppercase EMAIL fails Paddle.js validation.");
        Assert.IsFalse(
            checkoutJs.Contains("{ EMAIL: config.email }", StringComparison.Ordinal),
            "Upper-case EMAIL key must not be passed to Paddle.Checkout.open.");
        Assert.IsTrue(
            checkoutJs.Contains("checkout.loaded", StringComparison.Ordinal),
            "Checkout script must clear the button loading state when Paddle emits checkout.loaded.");
        Assert.IsTrue(
            checkoutJs.Contains("options.settings = { locale: config.locale };", StringComparison.Ordinal),
            "Checkout script must forward config.locale into Paddle.Checkout.open settings.");
        Assert.IsTrue(
            checkoutJs.Contains("initOptions.checkout = {", StringComparison.Ordinal),
            "Checkout script must forward config.locale into Paddle.Initialize checkout settings.");

        // Verify /Buy emits Paddle v2 locale code matching the active UI culture (zh-CN -> zh-Hans).
        using (var zhRequest = new HttpRequestMessage(HttpMethod.Get, "/Buy"))
        {
            zhRequest.Headers.Add("Cookie", ".AspNetCore.Culture=c%3Dzh-CN%7Cuic%3Dzh-CN");
            zhRequest.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 Chrome/131.0.0.0 Safari/537.36");
            var zhResp = await Http.SendAsync(zhRequest);
            Assert.AreEqual(HttpStatusCode.OK, zhResp.StatusCode);
            var zhHtml = await zhResp.Content.ReadAsStringAsync();
            Assert.Contains("data-paddle-locale=\"zh-Hans\"", zhHtml);
            Assert.DoesNotContain("data-mobile-wechat-hint", zhHtml);
        }

        // Verify /Buy shows desktop WeChat Pay hint ONLY for Chinese mobile/WeChat browsers.
        using (var zhMobileReq = new HttpRequestMessage(HttpMethod.Get, "/Buy"))
        {
            zhMobileReq.Headers.Add("Cookie", ".AspNetCore.Culture=c%3Dzh-CN%7Cuic%3Dzh-CN");
            zhMobileReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 Mobile Safari/537.36 MicroMessenger/8.0.50");
            var zhMobileResp = await Http.SendAsync(zhMobileReq);
            Assert.AreEqual(HttpStatusCode.OK, zhMobileResp.StatusCode);
            var zhMobileHtml = await zhMobileResp.Content.ReadAsStringAsync();
            Assert.Contains("data-mobile-wechat-hint", zhMobileHtml);
            Assert.Contains("Want to use WeChat Pay? Please open this page on a PC browser.", zhMobileHtml);
        }

        using (var enMobileReq = new HttpRequestMessage(HttpMethod.Get, "/Buy"))
        {
            enMobileReq.Headers.Add("Cookie", ".AspNetCore.Culture=c%3Den-US%7Cuic%3Den-US");
            enMobileReq.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Safari/604.1");
            var enMobileResp = await Http.SendAsync(enMobileReq);
            Assert.AreEqual(HttpStatusCode.OK, enMobileResp.StatusCode);
            var enMobileHtml = await enMobileResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("data-mobile-wechat-hint", enMobileHtml);
        }

        Assert.IsTrue(
            buyHtml.Contains("/scripts/paddle-checkout.js?v=", StringComparison.Ordinal),
            "Buy page must append a version hash to paddle-checkout.js so browsers and CDNs cannot serve stale JS.");

        var txId = $"txn_01jnull{Guid.NewGuid():N}"[..26];
        var claimToken = $"claim_{Guid.NewGuid():N}123456";
        var buyerEmail = "null-fields@example.com";

        // Reproduce real Paddle Billing v2 Sandbox webhook payload where optional object fields are explicit JSON null.
        var webhookResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_jnull_{Guid.NewGuid():N}",
            event_type = "transaction.completed",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_jnull_1",
            data = new
            {
                id = txId,
                status = "completed",
                customer_id = "ctm_01jnull1",
                invoice_number = (string?)null,
                currency_code = "USD",
                address = (object?)null,
                billing_details = (object?)null,
                customer = (object?)null,
                custom_data = new
                {
                    environment = "Live",
                    claim_token = claimToken,
                    customer_email = buyerEmail
                },
                details = new
                {
                    totals = new
                    {
                        currency_code = "USD",
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900",
                        fee = (string?)null,
                        earnings = (string?)null
                    }
                },
                items = new object[]
                {
                    new
                    {
                        quantity = 1,
                        price = (object?)null,
                        price_id = LiveProPriceId
                    }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, webhookResp.StatusCode);

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var order = await db.CommerceOrders
            .Include(o => o.LicenseCodes)
            .SingleOrDefaultAsync(o => o.ProviderTransactionId == txId);
        Assert.IsNotNull(order);
        Assert.AreEqual(CommerceOrderStatus.Fulfilled, order.Status);
        Assert.IsNull(order.BillingCountry);
        Assert.AreEqual(buyerEmail, order.CustomerEmail);
        Assert.HasCount(1, order.LicenseCodes);
    }

    [TestMethod]
    public async Task Webhook_QueuesFulfillmentEmailViaCanonTaskQueue_WithoutBlockingWebhookResponse()
    {
        var txId = $"txn_01async{Guid.NewGuid():N}"[..26];
        var eventId = $"evt_async_{Guid.NewGuid():N}";
        var buyerEmail = $"async-email-{Guid.NewGuid():N}@example.com";

        var webhookResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = eventId,
            event_type = "transaction.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_async_1",
            data = new
            {
                id = txId,
                status = "paid",
                customer_id = "ctm_01async1",
                currency_code = "USD",
                custom_data = new
                {
                    environment = "Live",
                    customer_email = buyerEmail
                },
                details = new
                {
                    totals = new
                    {
                        currency_code = "USD",
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900"
                    }
                },
                items = new object[]
                {
                    new
                    {
                        quantity = 1,
                        price = new { id = LiveProPriceId, product_id = "pro_01live" }
                    }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, webhookResp.StatusCode);

        var body = JObject.Parse(await webhookResp.Content.ReadAsStringAsync());
        Assert.IsTrue(body["received"]?.Value<bool>() ?? false);
        Assert.AreEqual("Processed", body["status"]?.Value<string>());

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var webhookEvent = await db.CommerceWebhookEvents
            .AsNoTracking()
            .SingleOrDefaultAsync(e => e.EventId == eventId);
        Assert.IsNotNull(webhookEvent);
        Assert.IsNotNull(webhookEvent.ProcessingNote);
        Assert.Contains($"Delivery email queued for {buyerEmail}", webhookEvent.ProcessingNote);

        // Wait briefly for Canon's background worker to process the queued email task and confirm no failure.
        var taskQueue = Server!.Services.GetRequiredService<ServiceTaskQueue>();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        TaskExecutionInfo? completedTask = null;
        while (DateTime.UtcNow < deadline)
        {
            completedTask = taskQueue.GetRecentCompletedTasks(TimeSpan.FromMinutes(1))
                .FirstOrDefault(t =>
                    t.QueueName == PaddleWebhookService.FulfillmentEmailQueueName &&
                    t.TaskName.Contains(txId, StringComparison.Ordinal));
            if (completedTask != null)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.IsNotNull(completedTask, "Fulfillment email must be queued and executed by Canon ServiceTaskQueue.");
        Assert.AreEqual(TaskExecutionStatus.Success, completedTask.Status);
    }

    [TestMethod]
    public async Task ResendOrderEmail_ExcludesRevokedKeyAfterReplacement_AndRefundRevokesReplacementKeyToo()
    {
        var txId = $"txn_01repl{Guid.NewGuid():N}"[..26];
        var buyerEmail = $"replace-test-{Guid.NewGuid():N}@example.com";

        // 1. Fulfill a paid Paddle order with 1 Pro license.
        var paidResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_repl_paid_{Guid.NewGuid():N}",
            event_type = "transaction.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_repl_1",
            data = new
            {
                id = txId,
                status = "paid",
                customer_id = "ctm_01repl1",
                currency_code = "USD",
                custom_data = new
                {
                    environment = "Live",
                    customer_email = buyerEmail
                },
                details = new
                {
                    totals = new
                    {
                        currency_code = "USD",
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900"
                    }
                },
                items = new object[]
                {
                    new
                    {
                        quantity = 1,
                        price = new { id = LiveProPriceId, product_id = "pro_01live" }
                    }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, paidResp.StatusCode);

        int orderId;
        int originalLicenseId;
        string originalFormattedCode;
        string replacementFormattedCode;
        int replacementLicenseId;

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var licenseService = scope.ServiceProvider.GetRequiredService<LicenseManagementService>();
            var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

            var order = await db.CommerceOrders
                .Include(o => o.LicenseCodes)
                .SingleAsync(o => o.ProviderTransactionId == txId);
            orderId = order.Id;
            var original = order.LicenseCodes.Single();
            originalLicenseId = original.Id;
            originalFormattedCode = LicenseCodeFormatter.FormatDisplay(original.Code);

            // 2. Customer support revokes and replaces the leaked license key.
            var replaceRes = await licenseService.RevokeAndReplaceAsync(
                originalLicenseId,
                "Customer accidentally exposed key in public screenshot",
                admin.Id,
                "127.0.0.1");
            Assert.IsTrue(replaceRes.Success);
            Assert.IsNotNull(replaceRes.ReplacementLicense);
            replacementLicenseId = replaceRes.ReplacementLicense.Id;
            replacementFormattedCode = LicenseCodeFormatter.FormatDisplay(replaceRes.ReplacementLicense.Code);

            // 3. ResendOrderEmailAsync must send ONLY the active replacement key and NEVER the revoked key.
            var capturingTransport = new CapturingSmtpEmailTransport();
            var emailService = new OrderEmailService(
                new FakeConfiguredSmtpSettingsProvider(),
                capturingTransport,
                scope.ServiceProvider.GetRequiredService<GlobalSettingsService>(),
                scope.ServiceProvider.GetRequiredService<IStringLocalizer<OrderEmailService>>(),
                scope.ServiceProvider.GetRequiredService<ILogger<OrderEmailService>>());
            var webhookService = new PaddleWebhookService(
                db,
                licenseService,
                scope.ServiceProvider.GetRequiredService<IPaddleApiClient>(),
                emailService,
                scope.ServiceProvider.GetRequiredService<ServiceTaskQueue>(),
                scope.ServiceProvider.GetRequiredService<ILogger<PaddleWebhookService>>());

            var resendRes = await webhookService.ResendOrderEmailAsync(orderId);
            Assert.IsTrue(resendRes.Success, resendRes.Message);
            Assert.HasCount(1, capturingTransport.SentMessages);
            var sent = capturingTransport.SentMessages[0];
            Assert.AreEqual(buyerEmail, sent.ToAddress);
            Assert.Contains(replacementFormattedCode, sent.TextBody);
            Assert.Contains(replacementFormattedCode, sent.HtmlBody);
            Assert.DoesNotContain(originalFormattedCode, sent.TextBody);
            Assert.DoesNotContain(originalFormattedCode, sent.HtmlBody);
        }

        // 4. If Paddle later approves a full refund/chargeback on this order, the replacement key MUST also be revoked!
        var refundResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_repl_refund_{Guid.NewGuid():N}",
            event_type = "adjustment.updated",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_repl_2",
            data = new
            {
                id = $"adj_01repl{Guid.NewGuid():N}"[..24],
                transaction_id = txId,
                action = "refund",
                type = "full",
                status = "approved",
                totals = new
                {
                    currency_code = "USD",
                    total = "-2900"
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, refundResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var order = await db.CommerceOrders.SingleAsync(o => o.Id == orderId);
            var original = await db.LicenseCodes.SingleAsync(c => c.Id == originalLicenseId);
            var replacement = await db.LicenseCodes.SingleAsync(c => c.Id == replacementLicenseId);

            Assert.AreEqual(CommerceOrderStatus.Refunded, order.Status);
            Assert.AreEqual(LicenseCodeStatus.Revoked, original.Status);
            Assert.AreEqual(LicenseCodeStatus.Refunded, replacement.Status,
                "Full refund must revoke replacement license keys linked to the same order.");
        }
    }

    [TestMethod]
    public async Task MultiplePartialRefunds_OlderAdjustmentReplay_DoesNotDoubleCountOrRevokeLicense()
    {
        var txId = $"txn_01part{Guid.NewGuid():N}"[..26];
        var buyerEmail = $"partial-replay-{Guid.NewGuid():N}@example.com";

        // 1. Fulfill a $29.00 (2900 minor units) Paddle order.
        var paidResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_part_paid_{Guid.NewGuid():N}",
            event_type = "transaction.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_part_paid",
            data = new
            {
                id = txId,
                status = "paid",
                customer_id = "ctm_01part1",
                currency_code = "USD",
                custom_data = new
                {
                    environment = "Live",
                    customer_email = buyerEmail
                },
                details = new
                {
                    totals = new
                    {
                        currency_code = "USD",
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900"
                    }
                },
                items = new object[]
                {
                    new
                    {
                        quantity = 1,
                        price = new { id = LiveProPriceId, product_id = "pro_01live" }
                    }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, paidResp.StatusCode);

        var adj1 = $"adj_01p1{Guid.NewGuid():N}"[..24];
        var adj2 = $"adj_01p2{Guid.NewGuid():N}"[..24];

        // 2. First partial refund adj_1 ($10.00).
        var refund1Resp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_part_r1_{Guid.NewGuid():N}",
            event_type = "adjustment.updated",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_part_r1",
            data = new
            {
                id = adj1,
                transaction_id = txId,
                action = "refund",
                type = "partial",
                status = "approved",
                totals = new { currency_code = "USD", total = "-1000" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, refund1Resp.StatusCode);

        // 3. Second partial refund adj_2 ($10.00). Total refunded = $20.00 < $29.00.
        var refund2Resp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_part_r2_{Guid.NewGuid():N}",
            event_type = "adjustment.updated",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_part_r2",
            data = new
            {
                id = adj2,
                transaction_id = txId,
                action = "refund",
                type = "partial",
                status = "approved",
                totals = new { currency_code = "USD", total = "-1000" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, refund2Resp.StatusCode);

        // 4. Paddle later sends another adjustment.updated for the OLDER adj_1 under a new event_id.
        // Previously LastAdjustmentId == adj_2 missed adj_1, double-counted $10 -> $30 >= $29, and wrongfully revoked the license!
        var replayAdj1Resp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_part_r1_replay_{Guid.NewGuid():N}",
            event_type = "adjustment.updated",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_part_r1_replay",
            data = new
            {
                id = adj1,
                transaction_id = txId,
                action = "refund",
                type = "partial",
                status = "approved",
                totals = new { currency_code = "USD", total = "-1000" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, replayAdj1Resp.StatusCode);

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var order = await db.CommerceOrders
            .Include(o => o.LicenseCodes)
            .SingleAsync(o => o.ProviderTransactionId == txId);
        Assert.AreEqual(2000L, order.RefundedMinor, "Replaying an older partial adjustment must never double-count RefundedMinor.");
        Assert.AreEqual(CommerceOrderStatus.PartiallyRefunded, order.Status, "Order must remain PartiallyRefunded and not escalate to Refunded.");
        var license = order.LicenseCodes.Single();
        Assert.AreEqual(LicenseCodeStatus.Issued, license.Status, "Customer license must remain Issued after non-full partial refunds.");

        var partialAuditCount = await db.LicenseAuditLogs.CountAsync(
            l => l.LicenseCodeId == license.Id && l.Action == "PartialRefundRecorded");
        Assert.AreEqual(2, partialAuditCount, "Replayed older adjustment must not emit duplicate PartialRefundRecorded audit entries.");
    }

    [TestMethod]
    public async Task CanceledOrder_StalePaidEventIgnored_QuantityOverflowBlocked_AndNegativeCurrencyFormatted()
    {
        // 1. Verify negative currency formatting places the minus sign before the symbol.
        Assert.AreEqual("-$29.00 USD", CurrencyFormatter.FormatMinorAmount(-2900, "USD"));
        Assert.AreEqual("-¥500 JPY", CurrencyFormatter.FormatMinorAmount(-500, "JPY"));

        // 2. Create a Pending order and cancel it via signed transaction.canceled webhook.
        var canceledTxId = $"txn_01canc{Guid.NewGuid():N}"[..26];
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.CommerceOrders.Add(new CommerceOrder
            {
                Environment = CommerceEnvironment.Live,
                Channel = LicenseIssueChannel.Paddle,
                ChannelAccount = "paddle-live",
                ProviderTransactionId = canceledTxId,
                CurrencyCode = "USD",
                SubtotalMinor = 2900,
                TotalMinor = 2900,
                Quantity = 1,
                Status = CommerceOrderStatus.Pending
            });
            await db.SaveChangesAsync();
        }

        var cancelResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_canc_{Guid.NewGuid():N}",
            event_type = "transaction.canceled",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_canc_1",
            data = new { id = canceledTxId, status = "canceled" }
        });
        Assert.AreEqual(HttpStatusCode.OK, cancelResp.StatusCode);

        // Stale transaction.paid arriving after transaction.canceled must NOT fulfill the canceled order.
        var stalePaidResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_canc_stale_paid_{Guid.NewGuid():N}",
            event_type = "transaction.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_canc_2",
            data = new
            {
                id = canceledTxId,
                status = "paid",
                customer_id = "ctm_01canc1",
                currency_code = "USD",
                custom_data = new { environment = "Live", customer_email = "canceled@example.com" },
                details = new { totals = new { currency_code = "USD", subtotal = "2900", discount = "0", tax = "0", total = "2900" } },
                items = new object[] { new { quantity = 1, price = new { id = LiveProPriceId, product_id = "pro_01live" } } }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, stalePaidResp.StatusCode);

        // 3. Hostile line items whose summed quantity would wrap around 32-bit int must be caught by MaxAutoFulfillQuantity.
        var overflowTxId = $"txn_01ovfl{Guid.NewGuid():N}"[..26];
        var overflowResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_ovfl_{Guid.NewGuid():N}",
            event_type = "transaction.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_ovfl_1",
            data = new
            {
                id = overflowTxId,
                status = "paid",
                customer_id = "ctm_01ovfl1",
                currency_code = "USD",
                custom_data = new { environment = "Live", customer_email = "overflow@example.com" },
                details = new { totals = new { currency_code = "USD", subtotal = "2900", discount = "0", tax = "0", total = "2900" } },
                items = new object[]
                {
                    new { quantity = 2_000_000_000, price = new { id = LiveProPriceId, product_id = "pro_01live" } },
                    new { quantity = 2_000_000_000, price = new { id = LiveProPriceId, product_id = "pro_01live" } }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, overflowResp.StatusCode);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var canceledOrder = await db.CommerceOrders
                .Include(o => o.LicenseCodes)
                .SingleAsync(o => o.ProviderTransactionId == canceledTxId);
            Assert.AreEqual(CommerceOrderStatus.Canceled, canceledOrder.Status);
            Assert.IsEmpty(canceledOrder.LicenseCodes, "Canceled order must never be fulfilled by a stale transaction.paid event.");

            var overflowOrder = await db.CommerceOrders
                .Include(o => o.LicenseCodes)
                .SingleAsync(o => o.ProviderTransactionId == overflowTxId);
            Assert.AreEqual(CommerceOrderStatus.FulfillmentFailed, overflowOrder.Status);
            Assert.IsEmpty(overflowOrder.LicenseCodes, "Overflow quantity payload must be blocked by the auto-fulfill safety cap.");
        }
    }

    [TestMethod]
    public async Task Webhook_CustomDataUiLocale_PersistsCustomerLocaleAndSendsLocalizedEmail()
    {
        var txId = $"txn_locale_{Guid.NewGuid():N}";
        const string buyerEmail = "tokyo-buyer@example.com";

        var webhookResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_locale_{Guid.NewGuid():N}",
            event_type = "transaction.completed",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_locale_1",
            data = new
            {
                id = txId,
                status = "completed",
                customer_id = "ctm_01locale1",
                currency_code = "USD",
                custom_data = new
                {
                    environment = "Live",
                    customer_email = buyerEmail,
                    ui_locale = "ja-JP"
                },
                details = new
                {
                    totals = new
                    {
                        currency_code = "USD",
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900"
                    }
                },
                items = new object[]
                {
                    new
                    {
                        quantity = 1,
                        price = new
                        {
                            id = LiveProPriceId,
                            product_id = "pro_01live"
                        }
                    }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, webhookResp.StatusCode);

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var order = await db.CommerceOrders.SingleAsync(o => o.ProviderTransactionId == txId);
        Assert.AreEqual("ja-JP", order.CustomerLocale);

        var capturingTransport = new CapturingSmtpEmailTransport();
        var emailService = new OrderEmailService(
            new FakeConfiguredSmtpSettingsProvider(),
            capturingTransport,
            scope.ServiceProvider.GetRequiredService<GlobalSettingsService>(),
            scope.ServiceProvider.GetRequiredService<IStringLocalizer<OrderEmailService>>(),
            scope.ServiceProvider.GetRequiredService<ILogger<OrderEmailService>>());
        var webhookService = new PaddleWebhookService(
            db,
            scope.ServiceProvider.GetRequiredService<LicenseManagementService>(),
            scope.ServiceProvider.GetRequiredService<IPaddleApiClient>(),
            emailService,
            scope.ServiceProvider.GetRequiredService<ServiceTaskQueue>(),
            scope.ServiceProvider.GetRequiredService<ILogger<PaddleWebhookService>>());

        var resendRes = await webhookService.ResendOrderEmailAsync(order.Id);
        Assert.IsTrue(resendRes.Success, resendRes.Message);
        Assert.Contains("(ja-JP)", resendRes.Message);
        Assert.HasCount(1, capturingTransport.SentMessages);

        var sent = capturingTransport.SentMessages[0];
        Assert.AreEqual(buyerEmail, sent.ToAddress);
        Assert.AreEqual("ja-JP", sent.CultureName);
        Assert.AreEqual("AnduinOS ライセンスセンター", sent.FromDisplayName);
        Assert.Contains("アクティベーションコードのご案内", sent.Subject);
        Assert.Contains("lang=\"ja-JP\"", sent.HtmlBody);
        Assert.Contains("注文概要", sent.HtmlBody);
        Assert.Contains("インストールガイド", sent.TextBody);

        // Verify admin ResendOrderEmailAsync localeOverride switches language and updates CustomerLocale.
        var zhResendRes = await webhookService.ResendOrderEmailAsync(order.Id, localeOverride: "zh-CN");
        Assert.IsTrue(zhResendRes.Success, zhResendRes.Message);
        Assert.Contains("(zh-CN)", zhResendRes.Message);
        Assert.HasCount(2, capturingTransport.SentMessages);
        var zhSent = capturingTransport.SentMessages[1];
        Assert.AreEqual("zh-CN", zhSent.CultureName);
        Assert.AreEqual("AnduinOS 许可中心", zhSent.FromDisplayName);
        Assert.AreEqual("您的 AnduinOS 2 Pro 激活码", zhSent.Subject);

        // Verify real-webhook pattern (customer_id only, no custom_data.ui_locale, no embedded customer)
        // recovers BOTH email and locale from Paddle /customers/{id} via GetCustomerAsync.
        var frTxId = $"txn_locapi_{Guid.NewGuid():N}";
        var frStubApi = new StubPaddleApiClient(
            transactionData: null,
            customerProfile: new PaddleCustomerProfile("paris-buyer@example.fr", "fr"));
        var frWebhookService = new PaddleWebhookService(
            db,
            scope.ServiceProvider.GetRequiredService<LicenseManagementService>(),
            frStubApi,
            emailService,
            scope.ServiceProvider.GetRequiredService<ServiceTaskQueue>(),
            scope.ServiceProvider.GetRequiredService<ILogger<PaddleWebhookService>>());
        var liveSettings = await scope.ServiceProvider.GetRequiredService<IPaddleSettingsProvider>().GetAsync();
        var frRawBody = JsonConvert.SerializeObject(new
        {
            event_id = $"evt_locapi_{Guid.NewGuid():N}",
            event_type = "transaction.completed",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_locapi_1",
            data = new
            {
                id = frTxId,
                status = "completed",
                customer_id = "ctm_01france",
                currency_code = "EUR",
                custom_data = new { environment = "Live" },
                details = new { totals = new { currency_code = "EUR", subtotal = "2900", discount = "0", tax = "0", total = "2900" } },
                items = new object[] { new { quantity = 1, price = new { id = LiveProPriceId, product_id = "pro_01live" } } }
            }
        });
        var frResult = await frWebhookService.ProcessWebhookAsync(frRawBody, liveSettings, "127.0.0.1");
        Assert.IsTrue(frResult.Accepted, frResult.Message);
        var frOrder = await db.CommerceOrders.SingleAsync(o => o.ProviderTransactionId == frTxId);
        Assert.AreEqual("paris-buyer@example.fr", frOrder.CustomerEmail);
        Assert.AreEqual("fr-FR", frOrder.CustomerLocale);
        var frResend = await frWebhookService.ResendOrderEmailAsync(frOrder.Id);
        Assert.IsTrue(frResend.Success, frResend.Message);
        Assert.Contains("(fr-FR)", frResend.Message);
        Assert.AreEqual("Centre de licences AnduinOS", capturingTransport.SentMessages[2].FromDisplayName);
        Assert.AreEqual("fr-FR", capturingTransport.SentMessages[2].CultureName);

        // Verify fallback to Paddle's customer.locale when custom_data.ui_locale is omitted (e.g., Payment Link).
        var deTxId = $"txn_locfb_{Guid.NewGuid():N}";
        var deResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_locfb_{Guid.NewGuid():N}",
            event_type = "transaction.completed",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_locfb_1",
            data = new
            {
                id = deTxId,
                status = "completed",
                customer_id = "ctm_01locfb1",
                currency_code = "EUR",
                customer = new
                {
                    email = "berlin-buyer@example.com",
                    locale = "de"
                },
                custom_data = new
                {
                    environment = "Live"
                },
                details = new
                {
                    totals = new
                    {
                        currency_code = "EUR",
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900"
                    }
                },
                items = new object[]
                {
                    new
                    {
                        quantity = 1,
                        price = new
                        {
                            id = LiveProPriceId,
                            product_id = "pro_01live"
                        }
                    }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, deResp.StatusCode);

        var deOrder = await db.CommerceOrders.SingleAsync(o => o.ProviderTransactionId == deTxId);
        Assert.AreEqual("de-DE", deOrder.CustomerLocale);

        // Verify CommerceAdmin renders the persisted CustomerLocale badges.
        await LoginAsAdmin();
        var adminResp = await Http.GetAsync("/CommerceAdmin");
        Assert.AreEqual(HttpStatusCode.OK, adminResp.StatusCode);
        var adminHtml = await adminResp.Content.ReadAsStringAsync();
        Assert.Contains(">zh-CN<", adminHtml);
        Assert.Contains(">fr-FR<", adminHtml);
        Assert.Contains(">de-DE<", adminHtml);
    }

    [TestMethod]
    public async Task LiveApprovedRefunds_EnqueueAlertCenterTasksOffLock_WithoutDuplicatingOnReplay()
    {
        // 1. Fulfill a paid Live order for high-risk full refund testing.
        var fullTxId = $"txn_01rfnd{Guid.NewGuid():N}"[..26];
        var fullAdjId = $"adj_01rfn{Guid.NewGuid():N}"[..24];
        var paidFullResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_rfnd_paid_{Guid.NewGuid():N}",
            event_type = "transaction.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_rfnd_paid_1",
            data = new
            {
                id = fullTxId,
                status = "paid",
                customer_id = "ctm_01rfnd1",
                currency_code = "USD",
                custom_data = new
                {
                    environment = "Live",
                    customer_email = $"refund-risk-{Guid.NewGuid():N}@example.com"
                },
                details = new
                {
                    totals = new
                    {
                        currency_code = "USD",
                        subtotal = "2900",
                        discount = "0",
                        tax = "580",
                        total = "3480"
                    }
                },
                items = new object[]
                {
                    new
                    {
                        quantity = 1,
                        price = new { id = LiveProPriceId, product_id = "pro_01live" }
                    }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, paidFullResp.StatusCode);

        // 2. Approved full refund flagged "High Chargeback Risk" must succeed and enqueue an alert task.
        var fullRefundResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_rfnd_full_{Guid.NewGuid():N}",
            event_type = "adjustment.updated",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_rfnd_full_1",
            data = new
            {
                id = fullAdjId,
                transaction_id = fullTxId,
                action = "refund",
                type = "full",
                reason = "High Chargeback Risk",
                status = "approved",
                totals = new { currency_code = "USD", total = "-3480" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, fullRefundResp.StatusCode);

        // 3. Replaying the exact same adjustment under a new event_id must NOT enqueue a second alert.
        var fullReplayResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_rfnd_full_replay_{Guid.NewGuid():N}",
            event_type = "adjustment.updated",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_rfnd_full_2",
            data = new
            {
                id = fullAdjId,
                transaction_id = fullTxId,
                action = "refund",
                type = "full",
                reason = "High Chargeback Risk",
                status = "approved",
                totals = new { currency_code = "USD", total = "-3480" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, fullReplayResp.StatusCode);

        // 4. Fulfill a second order and issue a standard partial refund.
        var partialTxId = $"txn_01prfn{Guid.NewGuid():N}"[..26];
        var partialAdjId = $"adj_01prf{Guid.NewGuid():N}"[..24];
        var paidPartialResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_prf_paid_{Guid.NewGuid():N}",
            event_type = "transaction.paid",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_prf_paid_1",
            data = new
            {
                id = partialTxId,
                status = "paid",
                customer_id = "ctm_01prf1",
                currency_code = "USD",
                custom_data = new
                {
                    environment = "Live",
                    customer_email = $"refund-part-{Guid.NewGuid():N}@example.com"
                },
                details = new
                {
                    totals = new
                    {
                        currency_code = "USD",
                        subtotal = "2900",
                        discount = "0",
                        tax = "0",
                        total = "2900"
                    }
                },
                items = new object[]
                {
                    new
                    {
                        quantity = 1,
                        price = new { id = LiveProPriceId, product_id = "pro_01live" }
                    }
                }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, paidPartialResp.StatusCode);

        var partialRefundResp = await PostSignedLiveWebhookAsync(new
        {
            event_id = $"evt_prf_part_{Guid.NewGuid():N}",
            event_type = "adjustment.updated",
            occurred_at = DateTime.UtcNow.ToString("O"),
            notification_id = "ntf_prf_part_1",
            data = new
            {
                id = partialAdjId,
                transaction_id = partialTxId,
                action = "refund",
                type = "partial",
                reason = "eu_withdrawal",
                status = "approved",
                totals = new { currency_code = "USD", total = "-1000" }
            }
        });
        Assert.AreEqual(HttpStatusCode.OK, partialRefundResp.StatusCode);

        var taskQueue = Server!.Services.GetRequiredService<ServiceTaskQueue>();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var recent = taskQueue.GetRecentCompletedTasks(TimeSpan.FromMinutes(1))
                .Where(t => t.QueueName == PaddleWebhookService.CommerceAlertQueueName)
                .ToList();
            if (recent.Any(t => t.TaskName.Contains(fullTxId, StringComparison.Ordinal)) &&
                recent.Any(t => t.TaskName.Contains(partialTxId, StringComparison.Ordinal)))
            {
                break;
            }

            await Task.Delay(50);
        }

        // Wait a short beat to ensure any accidental duplicate replay task would have drained too.
        await Task.Delay(250);
        var allRecent = taskQueue.GetRecentCompletedTasks(TimeSpan.FromMinutes(1))
            .Where(t => t.QueueName == PaddleWebhookService.CommerceAlertQueueName)
            .ToList();
        var fullAlertTasks = allRecent.Where(t => t.TaskName.Contains(fullTxId, StringComparison.Ordinal)).ToList();
        var partialAlertTasks = allRecent.Where(t => t.TaskName.Contains(partialTxId, StringComparison.Ordinal)).ToList();

        Assert.HasCount(1, fullAlertTasks, "Replayed adjustment must not enqueue a duplicate high-risk refund alert.");
        Assert.AreEqual(TaskExecutionStatus.Success, fullAlertTasks[0].Status);
        Assert.Contains("high-risk full refund", fullAlertTasks[0].TaskName);
        Assert.Contains(fullAdjId, fullAlertTasks[0].TaskName);

        Assert.HasCount(1, partialAlertTasks, "Partial refund must enqueue one alert task.");
        Assert.AreEqual(TaskExecutionStatus.Success, partialAlertTasks[0].Status);
        Assert.Contains("partial refund", partialAlertTasks[0].TaskName);
        Assert.DoesNotContain("high-risk", partialAlertTasks[0].TaskName);
        Assert.Contains(partialAdjId, partialAlertTasks[0].TaskName);

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var fullOrder = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == fullTxId);
        var partialOrder = await db.CommerceOrders.Include(o => o.LicenseCodes).SingleAsync(o => o.ProviderTransactionId == partialTxId);
        Assert.AreEqual(CommerceOrderStatus.Refunded, fullOrder.Status);
        Assert.AreEqual(LicenseCodeStatus.Refunded, fullOrder.LicenseCodes.Single().Status);
        Assert.AreEqual(CommerceOrderStatus.PartiallyRefunded, partialOrder.Status);
        Assert.AreEqual(LicenseCodeStatus.Issued, partialOrder.LicenseCodes.Single().Status);
    }

    private sealed class FakeConfiguredSmtpSettingsProvider : ISmtpSettingsProvider
    {
        public Task<SmtpSettings> GetAsync() => Task.FromResult(new SmtpSettings(
            Enabled: true,
            Host: "smtp.example.test",
            Port: 587,
            EnableSsl: true,
            Username: "noreply@example.test",
            Password: "secret",
            FromAddress: "noreply@example.test",
            FromDisplayName: "AnduinOS License Center"));
    }

    private sealed class CapturingSmtpEmailTransport : ISmtpEmailTransport
    {
        public List<EmailMessagePayload> SentMessages { get; } = [];

        public Task SendAsync(SmtpSettings settings, EmailMessagePayload payload, CancellationToken cancellationToken = default)
        {
            SentMessages.Add(payload);
            return Task.CompletedTask;
        }
    }

    private sealed class StubPaddleApiClient(
        JObject? transactionData,
        PaddleCustomerProfile? customerProfile = null) : IPaddleApiClient
    {
        public int TransactionLookupCount { get; private set; }

        public Task<PaddleCustomerProfile?> GetCustomerAsync(PaddleSettings settings, string customerId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(customerProfile);
        }

        public Task<string?> GetCustomerEmailAsync(PaddleSettings settings, string customerId, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(customerProfile?.Email);
        }

        public Task<JObject?> GetTransactionAsync(PaddleSettings settings, string transactionId, CancellationToken cancellationToken = default)
        {
            TransactionLookupCount++;
            return Task.FromResult(transactionData);
        }
    }
}
