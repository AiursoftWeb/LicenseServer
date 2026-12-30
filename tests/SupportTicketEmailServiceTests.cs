using System.Globalization;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.FileStorage;
using Aiursoft.LicenseServer.Services.Support;
using Aiursoft.LicenseServer.Tests.IntegrationTests;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public class SupportTicketEmailServiceTests : TestBase
{
    private sealed class RecordingEmailTransport : ISmtpEmailTransport
    {
        public List<EmailMessagePayload> Sent { get; } = [];
        public bool ShouldThrow { get; set; }

        public Task SendAsync(SmtpSettings settings, EmailMessagePayload payload, CancellationToken cancellationToken = default)
        {
            if (ShouldThrow)
            {
                throw new InvalidOperationException("Simulated SMTP outage.");
            }

            Sent.Add(payload);
            return Task.CompletedTask;
        }
    }

    private sealed class StaticSmtpSettingsProvider(SmtpSettings settings) : ISmtpSettingsProvider
    {
        public Task<SmtpSettings> GetAsync() => Task.FromResult(settings);
    }

    private sealed class StaticAlertCenterSettingsProvider(double escalationHours = 8d) : IAlertCenterSettingsProvider
    {
        public Task<AlertCenterSettings> GetAsync() => Task.FromResult(new AlertCenterSettings(
            Enabled: false,
            Endpoint: string.Empty,
            ApiKey: string.Empty,
            PublicBaseUrl: "https://licenses.anduinos.com",
            EscalationHours: escalationHours));
    }

    private sealed class DisabledAlertCenterClient : ISupportAlertCenterClient
    {
        public Task<bool> IsConfiguredAsync() => Task.FromResult(false);
        public Task<string?> BuildTicketInvestigateUrlAsync(int ticketId) => Task.FromResult<string?>(null);
        public Task<string?> BuildCommerceSearchUrlAsync(string? query) => Task.FromResult<string?>(null);
        public Task<string?> BuildIncidentUrlAsync(Guid incidentId) => Task.FromResult<string?>(null);
        public Task<AlertCenter.SDK.Models.CreateIncidentResponse> CreateIncidentAsync(AlertCenter.SDK.Models.CreateIncidentRequest request) => throw new NotSupportedException();
        public Task<AlertCenter.SDK.Models.GetIncidentResponse> GetIncidentAsync(Guid incidentId) => throw new NotSupportedException();
        public Task<AlertCenter.SDK.Models.CreateIncidentCommentResponse> CreateCommentAsync(Guid incidentId, AlertCenter.SDK.Models.CreateIncidentCommentRequest request) => throw new NotSupportedException();
        public Task<AlertCenter.SDK.Models.ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid incidentId, AlertCenter.SDK.Models.ChangeIncidentSeverityRequest request) => throw new NotSupportedException();
        public Task<AlertCenter.SDK.Models.MitigateIncidentResponse> MitigateAsync(Guid incidentId, AlertCenter.SDK.Models.MitigateIncidentRequest request) => throw new NotSupportedException();
        public Task<AlertCenter.SDK.Models.ResolveIncidentResponse> ResolveAsync(Guid incidentId, AlertCenter.SDK.Models.ResolveIncidentRequest request) => throw new NotSupportedException();
        public Task<AlertCenter.SDK.Models.ReopenIncidentResponse> ReopenAsync(Guid incidentId, AlertCenter.SDK.Models.ReopenIncidentRequest request) => throw new NotSupportedException();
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

    private static IStringLocalizer<SupportTicketEmailService> CreateRealLocalizer()
    {
        var factory = new ResourceManagerStringLocalizerFactory(
            Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }),
            NullLoggerFactory.Instance);
        return new StringLocalizer<SupportTicketEmailService>(factory);
    }

    [TestMethod]
    public void BuildEmails_ShouldUseConsistentThreadingHeadersAndSubjects()
    {
        var ticket = new SupportTicket
        {
            Id = 42,
            TicketNumber = "SUP-20261229-ABC123",
            Category = SupportTicketCategory.BillingAndAccount,
            Priority = SupportTicketPriority.Standard,
            Status = SupportTicketStatus.Open,
            Subject = "Cannot find my activation code",
            CustomerLocale = "fr-FR",
            CreatedAtUtc = new DateTime(2026, 12, 29, 7, 15, 0, DateTimeKind.Utc)
        };

        var localizer = CreateRealLocalizer();
        var created = SupportTicketEmailService.BuildTicketCreatedEmail(
            ticket,
            "luison@example.com",
            "I purchased AnduinOS 2 Pro with PayPal and cannot find my code.",
            attachmentFileName: "receipt.png",
            portalBaseUrl: "https://licenses.anduinos.com",
            fromAddress: "service@aiursoft.com",
            localizer: localizer);

        Assert.AreEqual("[SUP-20261229-ABC123] Cannot find my activation code", created.Subject);
        Assert.AreEqual("<support.ticket.42@aiursoft.com>", created.MessageId);
        Assert.IsNull(created.InReplyTo);
        Assert.IsNull(created.References);
        Assert.AreEqual("fr-FR", created.CultureName);
        Assert.AreEqual("Centre de licences AnduinOS", created.FromDisplayName);
        Assert.Contains("Facturation et compte", created.HtmlBody);
        Assert.Contains("https://licenses.anduinos.com/MySupport/Details/42", created.HtmlBody);
        Assert.Contains("receipt.png", created.HtmlBody);

        ticket.Status = SupportTicketStatus.WaitingForCustomer;
        var reply = new SupportTicketMessage
        {
            Id = 108,
            SupportTicketId = 42,
            AuthorDisplayNameSnapshot = "Anduin Xue",
            IsFromStaff = true,
            IsInternalNote = false,
            Content = "Bonjour !\nVotre commande a été associée à votre compte.",
            AttachmentPath = "support-attachments/staff/admin-1/invoice-secret.pdf",
            AttachmentFileName = "invoice-secret.pdf",
            CreatedAtUtc = new DateTime(2026, 12, 29, 8, 30, 0, DateTimeKind.Utc)
        };

        var staffReply = SupportTicketEmailService.BuildStaffReplyEmail(
            ticket,
            "luison@example.com",
            reply,
            portalBaseUrl: "https://licenses.anduinos.com",
            fromAddress: "service@aiursoft.com",
            localizer: localizer);

        Assert.AreEqual("Re: [SUP-20261229-ABC123] Cannot find my activation code", staffReply.Subject);
        Assert.AreEqual("<support.ticket.42.msg.108@aiursoft.com>", staffReply.MessageId);
        Assert.AreEqual("<support.ticket.42@aiursoft.com>", staffReply.InReplyTo);
        Assert.AreEqual("<support.ticket.42@aiursoft.com>", staffReply.References);
        Assert.Contains("invoice-secret.pdf", staffReply.HtmlBody);
        Assert.DoesNotContain("support-attachments/staff/admin-1", staffReply.HtmlBody);
        Assert.DoesNotContain("support-attachments/staff/admin-1", staffReply.TextBody);
        Assert.Contains("Voir le ticket et répondre", staffReply.TextBody);
        Assert.Contains("Voir le ticket et r&#233;pondre", staffReply.HtmlBody);

        var resolvedAt = new DateTime(2026, 12, 29, 9, 0, 0, DateTimeKind.Utc);
        var resolved = SupportTicketEmailService.BuildStatusUpdatedEmail(
            ticket,
            "luison@example.com",
            SupportTicketStatus.Resolved,
            resolvedAt,
            portalBaseUrl: "https://licenses.anduinos.com",
            fromAddress: "service@aiursoft.com",
            localizer: localizer);

        Assert.AreEqual("Re: [SUP-20261229-ABC123] Cannot find my activation code", resolved.Subject);
        Assert.AreEqual($"<support.ticket.42.status.resolved.{resolvedAt.Ticks}@aiursoft.com>", resolved.MessageId);
        Assert.AreEqual("<support.ticket.42@aiursoft.com>", resolved.InReplyTo);
        Assert.AreEqual("<support.ticket.42@aiursoft.com>", resolved.References);
        Assert.Contains("#15803d", resolved.HtmlBody);
        Assert.Contains("Résolu", resolved.TextBody);
        Assert.Contains("R&#233;solu", resolved.HtmlBody);
    }

    [TestMethod]
    public void BuildStaffReplyEmail_ForInternalNote_ThrowsAndHtmlEscapesUntrustedContent()
    {
        var ticket = new SupportTicket
        {
            Id = 55,
            TicketNumber = "SUP-20261229-XSS001",
            Category = SupportTicketCategory.Technical,
            Priority = SupportTicketPriority.Urgent,
            Status = SupportTicketStatus.WaitingForCustomer,
            Subject = "Crash on <script>alert(1)</script>",
            CustomerLocale = "en-US",
            CreatedAtUtc = new DateTime(2026, 12, 29, 7, 0, 0, DateTimeKind.Utc)
        };

        var internalNote = new SupportTicketMessage
        {
            Id = 1,
            IsFromStaff = true,
            IsInternalNote = true,
            Content = "Internal investigation note"
        };

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            SupportTicketEmailService.BuildStaffReplyEmail(ticket, "user@example.com", internalNote, "https://licenses.anduinos.com"));

        var publicReply = new SupportTicketMessage
        {
            Id = 2,
            AuthorDisplayNameSnapshot = "<b>Staff</b>",
            IsFromStaff = true,
            IsInternalNote = false,
            Content = "Try running <img src=x onerror=alert(1)>",
            AttachmentFileName = "<svg onload=alert(2)>.log",
            CreatedAtUtc = new DateTime(2026, 12, 29, 7, 10, 0, DateTimeKind.Utc)
        };

        var email = SupportTicketEmailService.BuildStaffReplyEmail(ticket, "user@example.com", publicReply, "https://licenses.anduinos.com");
        Assert.DoesNotContain("<script>", email.HtmlBody);
        Assert.DoesNotContain("<img src=x", email.HtmlBody);
        Assert.DoesNotContain("<svg onload", email.HtmlBody);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", email.HtmlBody);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", email.HtmlBody);
        Assert.Contains("&lt;svg onload=alert(2)&gt;.log", email.HtmlBody);
    }

    [TestMethod]
    public void BuildEmails_ForArSaAndZhCn_ShouldRenderRtlAndLocalizedStrings()
    {
        var localizer = CreateRealLocalizer();
        var arTicket = new SupportTicket
        {
            Id = 77,
            TicketNumber = "SUP-20261229-RTL777",
            Category = SupportTicketCategory.Technical,
            Priority = SupportTicketPriority.Urgent,
            Status = SupportTicketStatus.Resolved,
            Subject = "مشكلة في التفعيل",
            CustomerLocale = "ar-SA",
            CreatedAtUtc = new DateTime(2026, 12, 29, 6, 0, 0, DateTimeKind.Utc)
        };

        var arReply = new SupportTicketMessage
        {
            Id = 201,
            AuthorDisplayNameSnapshot = "فريق الدعم",
            IsFromStaff = true,
            IsInternalNote = false,
            Content = "تم حل المشكلة وتحديث الترخيص الخاص بك.",
            AttachmentFileName = "diag-report.log",
            CreatedAtUtc = new DateTime(2026, 12, 29, 6, 45, 0, DateTimeKind.Utc)
        };

        var arEmail = SupportTicketEmailService.BuildStaffReplyEmail(
            arTicket, "ar@example.com", arReply, "https://licenses.anduinos.com", "service@aiursoft.com", localizer);

        Assert.AreEqual("ar-SA", arEmail.CultureName);
        Assert.Contains("lang=\"ar-SA\" dir=\"rtl\"", arEmail.HtmlBody);
        Assert.Contains("border-right:4px solid #15803d", arEmail.HtmlBody);
        Assert.Contains("border-radius:7px 0 0 0", arEmail.HtmlBody);
        Assert.AreEqual("مركز تراخيص AnduinOS", arEmail.FromDisplayName);
        Assert.Contains("تم الحل", arEmail.HtmlBody);

        var zhTicket = new SupportTicket
        {
            Id = 88,
            TicketNumber = "SUP-20261229-ZHC888",
            Category = SupportTicketCategory.Technical,
            Priority = SupportTicketPriority.Urgent,
            Status = SupportTicketStatus.Open,
            Subject = "NVIDIA 驱动更新后黑屏",
            CustomerLocale = "zh-CN",
            CreatedAtUtc = new DateTime(2026, 12, 29, 7, 0, 0, DateTimeKind.Utc)
        };

        var zhCreated = SupportTicketEmailService.BuildTicketCreatedEmail(
            zhTicket, "zh@example.com", "更新后重启黑屏，已附日志。", "dmesg.log", "https://licenses.anduinos.com", "service@aiursoft.com", localizer);
        Assert.AreEqual("zh-CN", zhCreated.CultureName);
        Assert.AreEqual("AnduinOS 许可中心", zhCreated.FromDisplayName);
        Assert.Contains("AnduinOS 官方支持", zhCreated.HtmlBody);
        Assert.Contains("查看工单", zhCreated.HtmlBody);
        Assert.Contains("紧急优先 · 7×24 覆盖，25 分钟首次响应目标", zhCreated.TextBody);
        Assert.Contains("紧急优先 &#183; 7&#215;24 覆盖，25 分钟首次响应目标", zhCreated.HtmlBody);
        Assert.DoesNotContain("8 小时", zhCreated.TextBody);

        var enStandardTicket = new SupportTicket
        {
            Id = 89,
            TicketNumber = "SUP-20261229-STD889",
            Category = SupportTicketCategory.Technical,
            Priority = SupportTicketPriority.Standard,
            Status = SupportTicketStatus.Open,
            Subject = "Question about monitor scaling",
            CustomerLocale = "en-US",
            CreatedAtUtc = new DateTime(2026, 12, 29, 7, 5, 0, DateTimeKind.Utc)
        };
        var enStandard = SupportTicketEmailService.BuildTicketCreatedEmail(
            enStandardTicket, "en@example.com", "How do I tune fractional scaling?", null, "https://licenses.anduinos.com", "service@aiursoft.com", localizer);
        Assert.Contains("Standard · 24-hour initial response target", enStandard.TextBody);
    }

    [TestMethod]
    public async Task TicketLifecycle_ShouldTriggerExactlyThreeEmailTypesAndRespectSecurityBoundaries()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<TemplateDbContext>();
        var userManager = sp.GetRequiredService<UserManager<User>>();
        var globalSettings = sp.GetRequiredService<GlobalSettingsService>();
        var storageService = sp.GetRequiredService<StorageService>();

        var customerEmail = $"acct-{Guid.NewGuid():N}@aiursoft.test";
        var customer = new User
        {
            UserName = customerEmail,
            Email = customerEmail,
            DisplayName = "Virginio Luison"
        };
        Assert.IsTrue((await userManager.CreateAsync(customer, "Test-Password-123!")).Succeeded);

        var staffEmail = $"staff-{Guid.NewGuid():N}@aiursoft.test";
        var staff = new User
        {
            UserName = staffEmail,
            Email = staffEmail,
            DisplayName = "Anduin Xue"
        };
        Assert.IsTrue((await userManager.CreateAsync(staff, "Test-Password-123!")).Succeeded);

        var transport = new RecordingEmailTransport();
        var emailService = new SupportTicketEmailService(
            db,
            new StaticSmtpSettingsProvider(TestSmtp),
            transport,
            globalSettings,
            CreateRealLocalizer(),
            NullLogger<SupportTicketEmailService>.Instance);

        var taskQueue = sp.GetRequiredService<ServiceTaskQueue>();
        var supportService = new SupportTicketService(
            db,
            storageService,
            new StaticAlertCenterSettingsProvider(),
            new DisabledAlertCenterClient(),
            sp.GetRequiredService<ILogger<SupportTicketService>>(),
            taskQueue);

        // 1. Create billing ticket with French locale and DIFFERENT checkout email
        var created = await supportService.CreateTicketAsync(
            customer: customer,
            subject: "Cannot link my order",
            priority: SupportTicketPriority.Standard,
            content: "Paid with another PayPal email.",
            category: SupportTicketCategory.BillingAndAccount,
            orderTransactionId: "txn_01test_email_boundary",
            checkoutEmail: "other-checkout@example.com",
            customerLocale: "fr-FR");
        Assert.IsTrue(created.Success);
        Assert.IsNotNull(created.Ticket);
        Assert.AreEqual("fr-FR", created.Ticket.CustomerLocale);

        // Verify direct service send hits ONLY account email (never CheckoutEmail!)
        var initialMsgId = db.SupportTicketMessages.Single(m => m.SupportTicketId == created.Ticket.Id).Id;
        var createSend = await emailService.SendTicketCreatedEmailAsync(created.Ticket.Id, initialMsgId);
        Assert.IsTrue(createSend.Sent);
        Assert.HasCount(1, transport.Sent);
        Assert.AreEqual(customerEmail, transport.Sent[0].ToAddress);
        Assert.AreNotEqual("other-checkout@example.com", transport.Sent[0].ToAddress);
        Assert.AreEqual("fr-FR", transport.Sent[0].CultureName);

        int CountSupportEmailTasks() => taskQueue.GetAllTasks()
            .Count(t => t.QueueName == SupportTicketService.SupportEmailQueueName);

        // 2. Customer reply refreshes locale to zh-CN and must NOT trigger an email
        var beforeQueue = CountSupportEmailTasks();
        var custReply = await supportService.AddCustomerReplyAsync(
            created.Ticket.Id, customer, "I switched to Chinese UI.", customerLocale: "zh-CN");
        Assert.IsTrue(custReply.Success);
        Assert.AreEqual("zh-CN", custReply.Ticket!.CustomerLocale);
        Assert.AreEqual(beforeQueue, CountSupportEmailTasks(), "Customer self-reply must not enqueue email.");

        // 3. Internal note must NOT enqueue email
        var internalRes = await supportService.AddStaffReplyAsync(
            created.Ticket.Id, staff, "Internal billing check", isInternalNote: true);
        Assert.IsTrue(internalRes.Success);
        Assert.AreEqual(beforeQueue, CountSupportEmailTasks(), "Internal note must not enqueue email.");

        // 4. Assignment must NOT enqueue email
        var assignRes = await supportService.AssignTicketAsync(created.Ticket.Id, staff.Id);
        Assert.IsTrue(assignRes.Success);
        Assert.AreEqual(beforeQueue, CountSupportEmailTasks(), "Assignment must not enqueue email.");

        // 5. Status -> InProgress must NOT enqueue email
        var inProgressRes = await supportService.UpdateTicketStatusAsync(created.Ticket.Id, SupportTicketStatus.InProgress, staff);
        Assert.IsTrue(inProgressRes.Success);
        Assert.AreEqual(beforeQueue, CountSupportEmailTasks(), "InProgress must not enqueue email.");

        // 6. Staff public reply + simultaneous Resolved status -> exactly 1 merged email (not 2) in customer's latest zh-CN locale
        var prevCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        try
        {
            var staffReplyRes = await supportService.AddStaffReplyAsync(
                created.Ticket.Id,
                staff,
                "We have linked your order to your account!",
                isInternalNote: false,
                targetStatus: SupportTicketStatus.Resolved);
            Assert.IsTrue(staffReplyRes.Success);
            Assert.AreEqual(beforeQueue + 1, CountSupportEmailTasks(), "Staff reply + resolve must enqueue exactly 1 merged email.");

            var staffMsg = db.SupportTicketMessages
                .Where(m => m.SupportTicketId == created.Ticket.Id && m.IsFromStaff && !m.IsInternalNote)
                .OrderByDescending(m => m.Id)
                .First();
            var replySend = await emailService.SendStaffReplyEmailAsync(created.Ticket.Id, staffMsg.Id);
            Assert.IsTrue(replySend.Sent);
            Assert.HasCount(2, transport.Sent);
            Assert.AreEqual(customerEmail, transport.Sent[1].ToAddress);
            Assert.AreEqual("zh-CN", transport.Sent[1].CultureName);
            Assert.Contains("#15803d", transport.Sent[1].HtmlBody);
            Assert.Contains("已解决", transport.Sent[1].HtmlBody);
        }
        finally
        {
            CultureInfo.CurrentUICulture = prevCulture;
        }

        // 7. Re-applying identical Resolved status must NOT enqueue duplicate email
        var afterMergedQueue = CountSupportEmailTasks();
        var duplicateResolve = await supportService.UpdateTicketStatusAsync(created.Ticket.Id, SupportTicketStatus.Resolved, staff);
        Assert.IsTrue(duplicateResolve.Success);
        Assert.AreEqual(afterMergedQueue, CountSupportEmailTasks(), "No-op Resolved status must not enqueue email.");

        // 8. Standalone Closed status enqueues 1 email
        var closeRes = await supportService.UpdateTicketStatusAsync(created.Ticket.Id, SupportTicketStatus.Closed, staff);
        Assert.IsTrue(closeRes.Success);
        Assert.AreEqual(afterMergedQueue + 1, CountSupportEmailTasks(), "Standalone Closed must enqueue 1 email.");

        var closeSend = await emailService.SendTicketStatusUpdatedEmailAsync(created.Ticket.Id, SupportTicketStatus.Closed, DateTime.UtcNow);
        Assert.IsTrue(closeSend.Sent);
        Assert.HasCount(3, transport.Sent);
        Assert.AreEqual("zh-CN", transport.Sent[2].CultureName);
        Assert.Contains("已关闭", transport.Sent[2].HtmlBody);

        // 9. Customer self-resolve must NOT enqueue email
        var beforeSelfResolve = CountSupportEmailTasks();
        await supportService.UpdateTicketStatusAsync(created.Ticket.Id, SupportTicketStatus.Open, staff);
        var selfResolve = await supportService.ResolveByCustomerAsync(created.Ticket.Id, customer);
        Assert.IsTrue(selfResolve.Success);
        Assert.AreEqual(beforeSelfResolve, CountSupportEmailTasks(), "Customer self-resolve must not enqueue email.");

        // 10. SMTP failure must never throw
        transport.ShouldThrow = true;
        var failedSend = await emailService.SendTicketStatusUpdatedEmailAsync(created.Ticket.Id, SupportTicketStatus.Resolved, DateTime.UtcNow);
        Assert.IsFalse(failedSend.Sent);
        Assert.Contains("Simulated SMTP outage", failedSend.ErrorMessage!);

        // 11. Missing account email must NEVER fall back to CheckoutEmail
        transport.ShouldThrow = false;
        customer.Email = null;
        await db.SaveChangesAsync();
        var noAccountEmail = await emailService.SendTicketStatusUpdatedEmailAsync(created.Ticket.Id, SupportTicketStatus.Resolved, DateTime.UtcNow);
        Assert.IsFalse(noAccountEmail.Sent);
        Assert.HasCount(3, transport.Sent);
    }
}
