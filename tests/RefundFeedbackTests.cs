using System.Security.Claims;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.LicenseServer.Tests.IntegrationTests;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public class RefundFeedbackTests : TestBase
{
    private sealed class RecordingEmailTransport : ISmtpEmailTransport
    {
        public List<EmailMessagePayload> Sent { get; } = [];

        public Task SendAsync(SmtpSettings settings, EmailMessagePayload payload, CancellationToken cancellationToken = default)
        {
            Sent.Add(payload);
            return Task.CompletedTask;
        }
    }

    private sealed class StaticSmtpSettingsProvider(SmtpSettings settings) : ISmtpSettingsProvider
    {
        public Task<SmtpSettings> GetAsync() => Task.FromResult(settings);
    }

    private sealed class StaticAlertCenterSettingsProvider : IAlertCenterSettingsProvider
    {
        public Task<AlertCenterSettings> GetAsync() => Task.FromResult(new AlertCenterSettings(
            Enabled: true,
            Endpoint: "https://alertcenter.aiursoft.test",
            ApiKey: "test-key",
            PublicBaseUrl: "https://licenses.anduinos.com",
            EscalationHours: 8d));
    }

    private sealed class RecordingAlertCenterClient : ISupportAlertCenterClient
    {
        public List<CreateIncidentRequest> Created { get; } = [];

        public Task<bool> IsConfiguredAsync() => Task.FromResult(true);
        public Task<string?> BuildTicketInvestigateUrlAsync(int ticketId) => Task.FromResult<string?>(null);
        public Task<string?> BuildCommerceSearchUrlAsync(string searchQuery) => Task.FromResult<string?>(null);
        public Task<string?> BuildIncidentUrlAsync(Guid incidentId) => Task.FromResult<string?>(null);

        public Task<CreateIncidentResponse> CreateIncidentAsync(CreateIncidentRequest request)
        {
            Created.Add(request);
            return Task.FromResult(new CreateIncidentResponse { IncidentId = Guid.NewGuid() });
        }

        public Task<GetIncidentResponse> GetIncidentAsync(Guid incidentId) => throw new NotSupportedException();
        public Task<CreateIncidentCommentResponse> CreateCommentAsync(Guid incidentId, CreateIncidentCommentRequest request) => throw new NotSupportedException();
        public Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid incidentId, ChangeIncidentSeverityRequest request) => throw new NotSupportedException();
        public Task<MitigateIncidentResponse> MitigateAsync(Guid incidentId, MitigateIncidentRequest request) => throw new NotSupportedException();
        public Task<ResolveIncidentResponse> ResolveAsync(Guid incidentId, ResolveIncidentRequest request) => throw new NotSupportedException();
        public Task<ReopenIncidentResponse> ReopenAsync(Guid incidentId, ReopenIncidentRequest request) => throw new NotSupportedException();
    }

    private static readonly SmtpSettings TestSmtp = new(
        Enabled: true,
        Host: "mail.aiursoft.com",
        Port: 587,
        EnableSsl: true,
        Username: "service@aiursoft.com",
        Password: "secret",
        FromAddress: "service@aiursoft.com",
        FromDisplayName: "AnduinOS License Center");

    private static IStringLocalizer<RefundFeedbackEmailService> CreateRealEmailLocalizer()
    {
        var factory = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }),
            NullLoggerFactory.Instance);
        return new StringLocalizer<RefundFeedbackEmailService>(factory);
    }

    [TestMethod]
    public void IsFraudRefundReason_ShouldExcludeFraudButIncludeHighChargebackRiskAndEuWithdrawal()
    {
        Assert.IsTrue(RefundFeedbackService.IsFraudRefundReason("fraud"));
        Assert.IsTrue(RefundFeedbackService.IsFraudRefundReason("Suspected Fraudulent Purchase"));
        Assert.IsTrue(RefundFeedbackService.IsFraudRefundReason("stolen_card"));
        Assert.IsTrue(RefundFeedbackService.IsFraudRefundReason("unauthorized_transaction"));

        Assert.IsFalse(RefundFeedbackService.IsFraudRefundReason("High Chargeback Risk"));
        Assert.IsFalse(RefundFeedbackService.IsFraudRefundReason("eu_withdrawal"));
        Assert.IsFalse(RefundFeedbackService.IsFraudRefundReason("customer_request"));
        Assert.IsFalse(RefundFeedbackService.IsFraudRefundReason(null));
    }

    [TestMethod]
    public void BuildRefundApologyEmail_ShouldRenderLocalizedFrZhArRtlAndZeroPromotionalCopy()
    {
        var localizer = CreateRealEmailLocalizer();
        const string token = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var approvedAt = new DateTime(2026, 12, 29, 8, 15, 0, DateTimeKind.Utc);

        CommerceOrder MakeOrder(string? locale) => new()
        {
            Id = 8,
            Environment = CommerceEnvironment.Live,
            Channel = LicenseIssueChannel.Paddle,
            ProviderTransactionId = "txn_01refund_test_0001",
            CustomerEmail = "buyer@example.com",
            CustomerLocale = locale,
            Quantity = 1,
            TotalMinor = 3480,
            RefundedMinor = 3480,
            CurrencyCode = "USD",
            SellerParty = "Paddle",
            OurLegalEntity = "AIURSOFT LIMITED",
            Status = CommerceOrderStatus.Refunded,
            RefundedAtUtc = approvedAt
        };

        var fr = RefundFeedbackEmailService.BuildRefundApologyEmail(
            MakeOrder("fr-FR"), 3480, token, "https://licenses.anduinos.com", localizer, "AnduinOS License Center", approvedAt);
        Assert.AreEqual("fr-FR", fr.CultureName);
        Assert.AreEqual("Centre de licences AnduinOS", fr.FromDisplayName);
        Assert.Contains("Votre remboursement AnduinOS 2 Pro", fr.Subject);
        Assert.Contains($"https://licenses.anduinos.com/RefundFeedback/{token}", fr.HtmlBody);
        Assert.Contains($"https://licenses.anduinos.com/RefundFeedback/{token}", fr.TextBody);
        Assert.Contains("LUKS", fr.HtmlBody);
        Assert.Contains("#334155", fr.HtmlBody);

        var zh = RefundFeedbackEmailService.BuildRefundApologyEmail(
            MakeOrder("zh-CN"), 3480, token, "https://licenses.anduinos.com", localizer, "AnduinOS License Center", approvedAt);
        Assert.AreEqual("zh-CN", zh.CultureName);
        Assert.AreEqual("AnduinOS 许可中心", zh.FromDisplayName);
        Assert.Contains("您的本地文件与加密磁盘完全不受影响", zh.HtmlBody);
        Assert.Contains("提交反馈", zh.HtmlBody);
        Assert.DoesNotContain("100% 匿名", zh.HtmlBody);
        Assert.DoesNotContain("100% anonymous", fr.HtmlBody, StringComparison.OrdinalIgnoreCase);

        var ar = RefundFeedbackEmailService.BuildRefundApologyEmail(
            MakeOrder("ar-SA"), 3480, token, "https://licenses.anduinos.com", localizer, "AnduinOS License Center", approvedAt);
        Assert.AreEqual("ar-SA", ar.CultureName);
        Assert.Contains("lang=\"ar-SA\" dir=\"rtl\"", ar.HtmlBody);
        Assert.Contains("border-right:4px solid #0f766e", ar.HtmlBody);
        Assert.Contains("border-right:4px solid #334155", ar.HtmlBody);
    }

    [TestMethod]
    public async Task RefundApologyEmailAndFeedbackSubmission_ShouldEnforceDeduplicationAnonymityAndSev2Alert()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<TemplateDbContext>();
        var globalSettings = sp.GetRequiredService<GlobalSettingsService>();
        var taskQueue = sp.GetRequiredService<ServiceTaskQueue>();

        var liveOrder = new CommerceOrder
        {
            Environment = CommerceEnvironment.Live,
            Channel = LicenseIssueChannel.Paddle,
            ProviderTransactionId = $"txn_01live_apology_{Guid.NewGuid():N}",
            CustomerEmail = "luison-private@example.com",
            CustomerLocale = "fr-FR",
            Quantity = 1,
            TotalMinor = 3480,
            RefundedMinor = 3480,
            CurrencyCode = "USD",
            SellerParty = "Paddle",
            OurLegalEntity = "AIURSOFT LIMITED",
            Status = CommerceOrderStatus.Refunded,
            RefundedAtUtc = DateTime.UtcNow
        };
        var sandboxOrder = new CommerceOrder
        {
            Environment = CommerceEnvironment.Sandbox,
            Channel = LicenseIssueChannel.Paddle,
            ProviderTransactionId = $"txn_01sandbox_apology_{Guid.NewGuid():N}",
            CustomerEmail = "sandbox@example.com",
            Quantity = 1,
            TotalMinor = 2900,
            RefundedMinor = 2900,
            CurrencyCode = "USD",
            Status = CommerceOrderStatus.Refunded,
            RefundedAtUtc = DateTime.UtcNow
        };
        db.CommerceOrders.AddRange(liveOrder, sandboxOrder);
        await db.SaveChangesAsync();

        var transport = new RecordingEmailTransport();
        var emailService = new RefundFeedbackEmailService(
            db,
            new StaticSmtpSettingsProvider(TestSmtp),
            transport,
            globalSettings,
            CreateRealEmailLocalizer(),
            NullLogger<RefundFeedbackEmailService>.Instance);

        // Sandbox must never send apology email
        var sandboxSend = await emailService.SendQueuedRefundApologyEmailAsync(sandboxOrder.Id, 2900);
        Assert.IsFalse(sandboxSend.Sent);
        Assert.IsNotNull(sandboxSend.ErrorMessage);
        Assert.IsEmpty(transport.Sent);

        // Live full refund sends exactly once and stores SHA-256 token hash (never raw token)
        var liveSend = await emailService.SendQueuedRefundApologyEmailAsync(liveOrder.Id, 3480);
        Assert.IsTrue(liveSend.Sent);
        Assert.IsNull(liveSend.ErrorMessage);
        Assert.HasCount(1, transport.Sent);
        Assert.AreEqual("luison-private@example.com", transport.Sent[0].ToAddress);

        // Replay must NOT resend
        var replaySend = await emailService.SendQueuedRefundApologyEmailAsync(liveOrder.Id, 3480);
        Assert.IsFalse(replaySend.Sent);
        Assert.IsNotNull(replaySend.ErrorMessage);
        Assert.HasCount(1, transport.Sent);

        // Extract raw token from sent email URL
        var marker = "/RefundFeedback/";
        var idx = transport.Sent[0].TextBody.IndexOf(marker, StringComparison.Ordinal);
        Assert.IsGreaterThan(0, idx);
        var rawToken = transport.Sent[0].TextBody[(idx + marker.Length)..].Split(['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries)[0];
        Assert.AreEqual(64, rawToken.Length);

        var storedOrder = await db.CommerceOrders.AsNoTracking().SingleAsync(o => o.Id == liveOrder.Id);
        Assert.IsNotNull(storedOrder.RefundApologyEmailSentAtUtc);
        Assert.AreEqual(RefundFeedbackService.ComputeTokenHash(rawToken), storedOrder.RefundFeedbackTokenHash);
        Assert.AreNotEqual(rawToken, storedOrder.RefundFeedbackTokenHash);

        var feedbackService = new RefundFeedbackService(db, NullLogger<RefundFeedbackService>.Instance, taskQueue);

        // GET inspection is read-only and never consumes token (even across repeated link-scanner hits)
        var inspect1 = await feedbackService.InspectTokenAsync(rawToken);
        var inspect2 = await feedbackService.InspectTokenAsync(rawToken);
        Assert.AreEqual(RefundFeedbackTokenStatus.Valid, inspect1.Status);
        Assert.AreEqual(RefundFeedbackTokenStatus.Valid, inspect2.Status);
        Assert.AreEqual("fr-FR", inspect1.PreferredLocale);

        // Honeypot rejection does not consume token
        var botSubmit = await feedbackService.SubmitFeedbackAsync(
            rawToken, ["other"], "spam", null, honeypotWebsite: "https://spam.invalid");
        Assert.IsFalse(botSubmit.Success);
        Assert.AreEqual(RefundFeedbackTokenStatus.Valid, (await feedbackService.InspectTokenAsync(rawToken)).Status);

        // Empty feedback rejected and does not consume token
        var emptySubmit = await feedbackService.SubmitFeedbackAsync(rawToken, [], "   ", null);
        Assert.IsFalse(emptySubmit.Success);
        Assert.AreEqual(RefundFeedbackSubmitCode.EmptyFeedback, emptySubmit.Code);
        Assert.AreEqual(RefundFeedbackTokenStatus.Valid, (await feedbackService.InspectTokenAsync(rawToken)).Status);

        // Valid submission consumes token and saves feedback row without order/user PII columns
        var submit = await feedbackService.SubmitFeedbackAsync(
            rawToken,
            ["account_or_portal", "support_hard_to_find"],
            "Account registration took an hour and I could not find billing support.",
            optionalContactEmail: null,
            uiLocale: "fr-FR");
        Assert.IsTrue(submit.Success);
        Assert.IsNotNull(submit.FeedbackId);

        // Token is cleared and cannot be reused
        var afterOrder = await db.CommerceOrders.AsNoTracking().SingleAsync(o => o.Id == liveOrder.Id);
        Assert.IsNull(afterOrder.RefundFeedbackTokenHash);
        Assert.IsNotNull(afterOrder.RefundFeedbackSubmittedAtUtc);

        var replaySubmit = await feedbackService.SubmitFeedbackAsync(rawToken, ["other"], "second try", null);
        Assert.IsFalse(replaySubmit.Success);

        var savedFeedback = await db.RefundFeedbacks.AsNoTracking().SingleAsync(f => f.Id == submit.FeedbackId!.Value);
        Assert.AreEqual("fr-FR", savedFeedback.Locale);
        Assert.AreEqual("account_or_portal,support_hard_to_find", savedFeedback.ReasonTags);
        Assert.IsNull(savedFeedback.OptionalContactEmail);

        // Verify AlertCenter notification is standalone Sev2 with ZERO order/customer PII
        var fakeAlert = new RecordingAlertCenterClient();
        var commerceAlert = new CommerceAlertService(
            fakeAlert,
            new StaticAlertCenterSettingsProvider(),
            NullLogger<CommerceAlertService>.Instance);

        await commerceAlert.TryNotifyRefundFeedbackSubmittedAsync(
            savedFeedback.Id,
            savedFeedback.SubmittedAtUtc,
            savedFeedback.Locale,
            ["Account registration or license portal was confusing", "Could not find support when needed"],
            savedFeedback.Comment,
            savedFeedback.OptionalContactEmail);

        Assert.HasCount(1, fakeAlert.Created);
        var incident = fakeAlert.Created[0];
        Assert.AreEqual(SupportTicket.Sev2, incident.Level);
        Assert.AreEqual("https://licenses.anduinos.com/CommerceAdmin/RefundFeedback", incident.InvestigateUrl);
        Assert.IsNotNull(incident.Content);
        Assert.Contains("Account registration took an hour", incident.Content);
        Assert.DoesNotContain(liveOrder.ProviderTransactionId, incident.Content);
        Assert.DoesNotContain("luison-private@example.com", incident.Content);
    }

    [TestMethod]
    public async Task RefundFeedbackHttpEndpoints_ShouldRenderFormSetNoIndexAndGuardAdminPage()
    {
        // Missing token shows friendly invalid page with noindex
        var missingResp = await Http.GetAsync("/RefundFeedback");
        Assert.AreEqual(System.Net.HttpStatusCode.OK, missingResp.StatusCode);
        Assert.IsTrue(missingResp.Headers.TryGetValues("X-Robots-Tag", out var robots) &&
                      robots.Any(v => v.Contains("noindex", StringComparison.OrdinalIgnoreCase)));

        // Admin page redirects unauthenticated requests
        var adminResp = await Http.GetAsync("/CommerceAdmin/RefundFeedback");
        Assert.AreEqual(System.Net.HttpStatusCode.Redirect, adminResp.StatusCode);
    }

    [TestMethod]
    public async Task RefundFeedbackPermission_ShouldGateNavbarAndPageIndependentlyFromLicenses()
    {
        Assert.IsTrue(
            AppPermissions.GetAllPermissions().Any(p => p.Key == AppPermissionNames.CanReadRefundFeedback),
            "CanReadRefundFeedback must be registered in AppPermissions.");

        using (var seedScope = Server!.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.RefundFeedbacks.Add(new RefundFeedback
            {
                SubmittedAtUtc = DateTime.UtcNow,
                Locale = "zh-CN",
                ReasonTags = "account_or_portal",
                Comment = "RBAC visibility test feedback."
            });
            await db.SaveChangesAsync();
        }

        var (email, password) = await RegisterAndLoginAsync();

        // User without CanReadRefundFeedback: hidden from navbar and denied direct access
        var dashboardBefore = await Http.GetAsync("/Dashboard");
        Assert.AreEqual(System.Net.HttpStatusCode.OK, dashboardBefore.StatusCode);
        var dashboardBeforeHtml = await dashboardBefore.Content.ReadAsStringAsync();
        Assert.DoesNotContain("/CommerceAdmin/RefundFeedback", dashboardBeforeHtml);

        var deniedResp = await Http.GetAsync("/CommerceAdmin/RefundFeedback");
        Assert.AreEqual(System.Net.HttpStatusCode.Redirect, deniedResp.StatusCode);

        // Grant ONLY CanReadRefundFeedback (without CanReadAllLicenses)
        using (var roleScope = Server!.Services.CreateScope())
        {
            var roleManager = roleScope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
            var userManager = roleScope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var role = new IdentityRole("FeedbackReviewers");
            await roleManager.CreateAsync(role);
            await roleManager.AddClaimAsync(role, new Claim(AppPermissions.Type, AppPermissionNames.CanReadRefundFeedback));
            var user = await userManager.FindByEmailAsync(email);
            Assert.IsNotNull(user);
            await userManager.AddToRoleAsync(user, role.Name!);
        }

        // Re-login to refresh claims cookie
        await PostForm("/Account/Logoff", new Dictionary<string, string>(), tokenUrl: "/Dashboard");
        var reloginResp = await PostForm("/Account/Login", new Dictionary<string, string>
        {
            { "EmailOrUserName", email },
            { "Password", password }
        });
        Assert.AreEqual(System.Net.HttpStatusCode.Found, reloginResp.StatusCode);

        // Navbar now shows Refund Feedback link
        var dashboardAfter = await Http.GetAsync("/Dashboard");
        Assert.AreEqual(System.Net.HttpStatusCode.OK, dashboardAfter.StatusCode);
        var dashboardAfterHtml = await dashboardAfter.Content.ReadAsStringAsync();
        Assert.Contains("/CommerceAdmin/RefundFeedback", dashboardAfterHtml);

        // Direct access succeeds, shows feedback, hides Commerce & Orders back link
        var allowedResp = await Http.GetAsync("/CommerceAdmin/RefundFeedback");
        Assert.AreEqual(System.Net.HttpStatusCode.OK, allowedResp.StatusCode);
        var allowedHtml = await allowedResp.Content.ReadAsStringAsync();
        Assert.Contains("RBAC visibility test feedback.", allowedHtml);
        Assert.DoesNotContain("Back to Commerce", allowedHtml);

        // Still denied access to Commerce & Orders (which requires CanReadAllLicenses)
        var commerceDenied = await Http.GetAsync("/CommerceAdmin");
        Assert.AreEqual(System.Net.HttpStatusCode.Redirect, commerceDenied.StatusCode);
    }
}
