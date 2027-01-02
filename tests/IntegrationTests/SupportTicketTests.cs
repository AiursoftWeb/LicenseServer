using System.Net;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.FileStorage;
using Aiursoft.LicenseServer.Services.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class SupportTicketTests : TestBase
{
    private sealed class FakeAlertCenterSettingsProvider(double escalationHours = 8d) : IAlertCenterSettingsProvider
    {
        public Task<AlertCenterSettings> GetAsync() => Task.FromResult(new AlertCenterSettings(
            Enabled: true,
            Endpoint: "https://alert.example.test",
            ApiKey: "test-api-key",
            PublicBaseUrl: "https://license.example.test",
            EscalationHours: escalationHours));
    }

    private sealed class FakeIncidentRecord
    {
        public Guid IncidentId { get; init; } = Guid.NewGuid();
        public Guid Version { get; set; } = Guid.NewGuid();
        public Guid ReportId { get; init; }
        public string Title { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public string Level { get; set; } = "sev3";
        public string Status { get; set; } = "new";
        public string? InvestigateUrl { get; set; }
        public List<string> Comments { get; } = [];
        public List<string> SeverityHistory { get; } = [];
    }

    private sealed class FakeSupportAlertCenterClient : ISupportAlertCenterClient
    {
        public bool Configured { get; set; } = true;
        public bool ThrowOnCreate { get; set; }
        public Dictionary<Guid, FakeIncidentRecord> Incidents { get; } = new();
        public List<(Guid IncidentId, string Level, string Reason)> SeverityChanges { get; } = [];
        public List<Guid> MitigatedIds { get; } = [];
        public List<Guid> ResolvedIds { get; } = [];
        public List<Guid> ReopenedIds { get; } = [];

        public Task<bool> IsConfiguredAsync() => Task.FromResult(Configured);

        public Task<string?> BuildTicketInvestigateUrlAsync(int ticketId) =>
            Task.FromResult<string?>($"https://license.example.test/SupportAdmin/Details/{ticketId}");

        public Task<string?> BuildCommerceSearchUrlAsync(string searchQuery) =>
            Task.FromResult(string.IsNullOrWhiteSpace(searchQuery)
                ? null
                : $"https://license.example.test/CommerceAdmin/Index?searchQuery={Uri.EscapeDataString(searchQuery.Trim())}");

        public Task<string?> BuildIncidentUrlAsync(Guid incidentId) =>
            Task.FromResult<string?>($"https://alert.example.test/Incidents/Details/{incidentId}");

        public Task<CreateIncidentResponse> CreateIncidentAsync(CreateIncidentRequest request)
        {
            if (ThrowOnCreate)
            {
                throw new InvalidOperationException("Simulated AlertCenter outage.");
            }

            var existing = Incidents.Values.FirstOrDefault(i => i.ReportId == request.ReportId);
            if (existing != null)
            {
                return Task.FromResult(new CreateIncidentResponse
                {
                    IncidentId = existing.IncidentId,
                    ReportId = existing.ReportId,
                    Duplicate = true,
                    ReceivedAtUtc = DateTimeOffset.UtcNow
                });
            }

            var record = new FakeIncidentRecord
            {
                ReportId = request.ReportId,
                Title = request.Title,
                Content = request.Content ?? string.Empty,
                Level = request.Level,
                Status = "new",
                InvestigateUrl = request.InvestigateUrl
            };
            record.SeverityHistory.Add(request.Level);
            Incidents[record.IncidentId] = record;

            return Task.FromResult(new CreateIncidentResponse
            {
                IncidentId = record.IncidentId,
                ReportId = record.ReportId,
                Duplicate = false,
                ReceivedAtUtc = DateTimeOffset.UtcNow
            });
        }

        public Task<GetIncidentResponse> GetIncidentAsync(Guid incidentId)
        {
            var record = Incidents[incidentId];
            return Task.FromResult(new GetIncidentResponse
            {
                Incident = new IncidentDetails
                {
                    IncidentId = record.IncidentId,
                    Version = record.Version,
                    ReportId = record.ReportId,
                    Title = record.Title,
                    Level = record.Level,
                    Status = record.Status,
                    InvestigateUrl = record.InvestigateUrl
                }
            });
        }

        public Task<CreateIncidentCommentResponse> CreateCommentAsync(Guid incidentId, CreateIncidentCommentRequest request)
        {
            Incidents[incidentId].Comments.Add(request.Markdown);
            return Task.FromResult(new CreateIncidentCommentResponse { CommentId = Guid.NewGuid() });
        }

        public Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid incidentId, ChangeIncidentSeverityRequest request)
        {
            var record = Incidents[incidentId];
            Assert.AreEqual(record.Version, request.Version, "AlertCenter optimistic concurrency version mismatch.");
            record.Level = request.Level;
            record.Version = Guid.NewGuid();
            record.SeverityHistory.Add(request.Level);
            SeverityChanges.Add((incidentId, request.Level, request.Reason));
            return Task.FromResult(new ChangeIncidentSeverityResponse());
        }

        public Task<MitigateIncidentResponse> MitigateAsync(Guid incidentId, MitigateIncidentRequest request)
        {
            var record = Incidents[incidentId];
            Assert.AreEqual(record.Version, request.Version);
            Assert.IsTrue(
                string.Equals(record.Status, "new", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(record.Status, "acked", StringComparison.OrdinalIgnoreCase),
                $"AlertCenter MitigateAsync expects an active incident status ('new' or legacy 'acked'), got '{record.Status}'.");
            record.Status = "mitigated";
            record.Version = Guid.NewGuid();
            MitigatedIds.Add(incidentId);
            return Task.FromResult(new MitigateIncidentResponse());
        }

        public Task<ResolveIncidentResponse> ResolveAsync(Guid incidentId, ResolveIncidentRequest request)
        {
            var record = Incidents[incidentId];
            Assert.AreEqual(record.Version, request.Version);
            record.Status = "resolved";
            record.Version = Guid.NewGuid();
            ResolvedIds.Add(incidentId);
            return Task.FromResult(new ResolveIncidentResponse());
        }

        public Task<ReopenIncidentResponse> ReopenAsync(Guid incidentId, ReopenIncidentRequest request)
        {
            var record = Incidents[incidentId];
            Assert.AreEqual(record.Version, request.Version);
            record.Status = "new";
            record.Version = Guid.NewGuid();
            ReopenedIds.Add(incidentId);
            return Task.FromResult(new ReopenIncidentResponse());
        }
    }

    [TestInitialize]
    public override async Task CreateServer()
    {
        await base.CreateServer();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        db.SupportTicketMessages.RemoveRange(db.SupportTicketMessages);
        db.SupportTickets.RemoveRange(db.SupportTickets);
        await db.SaveChangesAsync();
    }

    private SupportTicketService CreateServiceWithFakeAlertCenter(
        IServiceProvider sp,
        FakeSupportAlertCenterClient fakeAlertCenter,
        double escalationHours = 8d)
    {
        return new SupportTicketService(
            sp.GetRequiredService<TemplateDbContext>(),
            sp.GetRequiredService<StorageService>(),
            new FakeAlertCenterSettingsProvider(escalationHours),
            fakeAlertCenter,
            sp.GetRequiredService<ILogger<SupportTicketService>>());
    }

    private async Task<User> CreateUserWithActiveProLicenseAsync(
        IServiceProvider sp,
        string emailPrefix,
        DateTime supportStartUtc,
        int licenseCount = 1)
    {
        var userManager = sp.GetRequiredService<UserManager<User>>();
        var db = sp.GetRequiredService<TemplateDbContext>();
        var email = $"{emailPrefix}-{Guid.NewGuid():N}@aiursoft.test";
        var user = new User
        {
            UserName = email,
            Email = email,
            DisplayName = $"Test {emailPrefix}"
        };
        var createRes = await userManager.CreateAsync(user, "Test-Password-123!");
        Assert.IsTrue(createRes.Succeeded);

        for (var i = 0; i < licenseCount; i++)
        {
            var code = new LicenseCode
            {
                Code = $"PRO{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
                Status = LicenseCodeStatus.Issued,
                Channel = LicenseIssueChannel.Website,
                OwnerUserId = user.Id,
                IssuedAtUtc = supportStartUtc.AddDays(i * 10),
                BoundAtUtc = supportStartUtc.AddDays(i * 10),
                SupportStartAtUtc = supportStartUtc.AddDays(i * 10),
                SupportExpiresAtUtc = supportStartUtc.AddDays(i * 10).AddYears(1)
            };
            db.LicenseCodes.Add(code);
        }

        await db.SaveChangesAsync();
        return user;
    }

    [TestMethod]
    public async Task StandardTicketStartsAtSev3AndEscalatesToSev2After8Hours()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient();
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);

        var t0 = new DateTime(2026, 6, 1, 8, 0, 0, DateTimeKind.Utc);
        var customer = await CreateUserWithActiveProLicenseAsync(sp, "std-sla", t0.AddDays(-5));

        var createResult = await service.CreateTicketAsync(
            customer: customer,
            subject: "Wi-Fi driver drops after suspend",
            priority: SupportTicketPriority.Standard,
            content: "After waking from sleep, Wi-Fi requires toggling airplane mode.",
            nowUtc: t0);

        Assert.IsTrue(createResult.Success, createResult.Message);
        Assert.IsNotNull(createResult.Ticket);
        var ticket = createResult.Ticket;
        Assert.AreEqual(SupportTicket.Sev3, ticket.AlertCenterLevel);
        Assert.IsFalse(ticket.IsEscalated);
        Assert.IsNotNull(ticket.AlertCenterIncidentId);
        Assert.AreEqual(t0, ticket.AwaitingSupportSinceUtc);

        var incident = fakeAlert.Incidents[ticket.AlertCenterIncidentId.Value];
        Assert.AreEqual(SupportTicket.Sev3, incident.Level);
        Assert.AreEqual($"https://license.example.test/SupportAdmin/Details/{ticket.Id}", incident.InvestigateUrl);

        // 7h 59m later: must NOT escalate yet.
        var sweepBefore = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(7).AddMinutes(59));
        Assert.AreEqual(0, sweepBefore.EscalatedCount);
        Assert.AreEqual(SupportTicket.Sev3, incident.Level);

        // 8h 01m later: MUST escalate sev3 -> sev2!
        var sweepAfter = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(8).AddMinutes(1));
        Assert.AreEqual(1, sweepAfter.EscalatedCount);
        Assert.AreEqual(0, sweepAfter.SyncFailureCount);

        var db = sp.GetRequiredService<TemplateDbContext>();
        var refreshed = await db.SupportTickets.AsNoTracking().FirstAsync(t => t.Id == ticket.Id);
        Assert.AreEqual(SupportTicket.Sev2, refreshed.AlertCenterLevel);
        Assert.IsTrue(refreshed.IsEscalated);
        Assert.AreEqual(SupportTicket.Sev2, incident.Level);
        Assert.HasCount(1, fakeAlert.SeverityChanges);
        Assert.AreEqual(SupportTicket.Sev2, fakeAlert.SeverityChanges[0].Level);
        Assert.IsEmpty(fakeAlert.ReopenedIds, "SLA escalation on an already 'new' AlertCenter incident must not call ReopenAsync.");
        CollectionAssert.AreEqual(new[] { SupportTicket.Sev3, SupportTicket.Sev2 }, incident.SeverityHistory);
        Assert.IsTrue(incident.Comments.Any(c => c.Contains("SLA Escalation", StringComparison.Ordinal)));

        // 24h later: capped at sev2 (never escalates to sev1).
        var sweepLater = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(24));
        Assert.AreEqual(0, sweepLater.EscalatedCount);
        Assert.AreEqual(SupportTicket.Sev2, incident.Level);
        Assert.HasCount(1, fakeAlert.SeverityChanges);
    }

    [TestMethod]
    public async Task UrgentTicketStartsAtSev2AndEscalatesToSev1After8Hours()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient();
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);

        var t0 = new DateTime(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);
        var customer = await CreateUserWithActiveProLicenseAsync(sp, "urg-sla", t0.AddDays(-5));

        var createResult = await service.CreateTicketAsync(
            customer: customer,
            subject: "Production workstation fails to boot after kernel update",
            priority: SupportTicketPriority.Urgent,
            content: "LUKS unlock succeeds then kernel panics immediately.",
            nowUtc: t0);

        Assert.IsTrue(createResult.Success, createResult.Message);
        var ticket = createResult.Ticket!;
        Assert.AreEqual(SupportTicket.Sev2, ticket.AlertCenterLevel);
        Assert.IsNotNull(ticket.AlertCenterIncidentId);

        var incident = fakeAlert.Incidents[ticket.AlertCenterIncidentId.Value];
        Assert.AreEqual(SupportTicket.Sev2, incident.Level);

        // 8h later: MUST escalate sev2 -> sev1!
        var sweep = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(8));
        Assert.AreEqual(1, sweep.EscalatedCount);
        Assert.AreEqual(SupportTicket.Sev1, incident.Level);

        var db = sp.GetRequiredService<TemplateDbContext>();
        var refreshed = await db.SupportTickets.AsNoTracking().FirstAsync(t => t.Id == ticket.Id);
        Assert.AreEqual(SupportTicket.Sev1, refreshed.AlertCenterLevel);
        Assert.IsTrue(refreshed.IsEscalated);

        // Never escalates again.
        var sweep2 = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(48));
        Assert.AreEqual(0, sweep2.EscalatedCount);
        Assert.AreEqual(SupportTicket.Sev1, incident.Level);
    }

    [TestMethod]
    public async Task StaffPublicReplyPausesSlaClockAndCustomerFollowUpRestartsItWhileInternalNoteDoesNotPause()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient();
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);
        var db = sp.GetRequiredService<TemplateDbContext>();

        var t0 = new DateTime(2026, 6, 2, 10, 0, 0, DateTimeKind.Utc);
        var customer = await CreateUserWithActiveProLicenseAsync(sp, "reply-sla", t0.AddDays(-1));
        var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

        var createResult = await service.CreateTicketAsync(
            customer,
            "Bluetooth headset crackling",
            SupportTicketPriority.Standard,
            "Audio crackles under PipeWire.",
            nowUtc: t0);
        Assert.IsTrue(createResult.Success);
        var ticketId = createResult.Ticket!.Id;
        var incidentId = createResult.Ticket.AlertCenterIncidentId!.Value;

        // T+2h: Staff posts an internal note -> must NOT pause SLA clock or change status.
        var noteRes = await service.AddStaffReplyAsync(
            ticketId,
            admin,
            "Internal: Check PipeWire quantum logs before replying.",
            isInternalNote: true,
            nowUtc: t0.AddHours(2));
        Assert.IsTrue(noteRes.Success);
        var afterNote = await db.SupportTickets.AsNoTracking().FirstAsync(t => t.Id == ticketId);
        Assert.AreEqual(SupportTicketStatus.Open, afterNote.Status);
        Assert.AreEqual(t0, afterNote.AwaitingSupportSinceUtc);
        Assert.IsNull(afterNote.FirstAgentReplyAtUtc);

        // T+3h: Staff posts a public reply -> pauses SLA clock and mitigates AlertCenter incident.
        var replyRes = await service.AddStaffReplyAsync(
            ticketId,
            admin,
            "Please share output of `pw-top` and `pactl info`.",
            isInternalNote: false,
            targetStatus: SupportTicketStatus.WaitingForCustomer,
            nowUtc: t0.AddHours(3));
        Assert.IsTrue(replyRes.Success);

        var afterReply = await db.SupportTickets.AsNoTracking().FirstAsync(t => t.Id == ticketId);
        Assert.AreEqual(SupportTicketStatus.WaitingForCustomer, afterReply.Status);
        Assert.IsNull(afterReply.AwaitingSupportSinceUtc);
        Assert.AreEqual(t0.AddHours(3), afterReply.FirstAgentReplyAtUtc);
        Assert.AreEqual("mitigated", fakeAlert.Incidents[incidentId].Status);

        // T+15h (12h later, waiting on customer): must NOT escalate!
        var sweepWaiting = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(15));
        Assert.AreEqual(0, sweepWaiting.EscalatedCount);
        Assert.AreEqual(SupportTicket.Sev3, fakeAlert.Incidents[incidentId].Level);

        // T+20h: Customer replies -> reopens AlertCenter incident & restarts 8h SLA timer.
        var customerReplyRes = await service.AddCustomerReplyAsync(
            ticketId,
            customer,
            "Here is the pw-top output: xrun count climbs steadily.",
            nowUtc: t0.AddHours(20));
        Assert.IsTrue(customerReplyRes.Success);

        var afterCustomerReply = await db.SupportTickets.AsNoTracking().FirstAsync(t => t.Id == ticketId);
        Assert.AreEqual(SupportTicketStatus.Open, afterCustomerReply.Status);
        Assert.AreEqual(t0.AddHours(20), afterCustomerReply.AwaitingSupportSinceUtc);
        Assert.AreEqual("new", fakeAlert.Incidents[incidentId].Status);

        // T+27h (7h after customer follow-up): still sev3.
        var sweep7h = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(27));
        Assert.AreEqual(0, sweep7h.EscalatedCount);
        Assert.AreEqual(SupportTicket.Sev3, fakeAlert.Incidents[incidentId].Level);

        // T+28h 05m (8h+ after customer follow-up): escalates sev3 -> sev2 without spurious reopen!
        var sweep8h = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(28).AddMinutes(5));
        Assert.AreEqual(1, sweep8h.EscalatedCount);
        Assert.AreEqual(SupportTicket.Sev2, fakeAlert.Incidents[incidentId].Level);
        Assert.HasCount(1, fakeAlert.MitigatedIds);
        Assert.HasCount(1, fakeAlert.ReopenedIds);
        CollectionAssert.Contains(fakeAlert.MitigatedIds, incidentId);
        CollectionAssert.Contains(fakeAlert.ReopenedIds, incidentId);

        // Customer marks ticket resolved -> AlertCenter incident resolves cleanly.
        var resolveRes = await service.ResolveByCustomerAsync(ticketId, customer, nowUtc: t0.AddHours(29));
        Assert.IsTrue(resolveRes.Success);
        Assert.AreEqual("resolved", fakeAlert.Incidents[incidentId].Status);
        CollectionAssert.Contains(fakeAlert.ResolvedIds, incidentId);
    }

    [TestMethod]
    public async Task AlertCenterLifecycleSync_MatchesRealNewAndAckedStatusesWithoutSpuriousReopen()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient();
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);
        var db = sp.GetRequiredService<TemplateDbContext>();

        var t0 = new DateTime(2027, 1, 2, 10, 0, 0, DateTimeKind.Utc);
        var customer = await CreateUserWithActiveProLicenseAsync(sp, "ac-status-sync", t0.AddDays(-2));
        var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

        var created = await service.CreateTicketAsync(
            customer,
            "Billing question on Pro activation",
            SupportTicketPriority.Standard,
            "Initial inquiry.",
            nowUtc: t0,
            category: SupportTicketCategory.BillingAndAccount);
        Assert.IsTrue(created.Success, created.Message);
        var ticketId = created.Ticket!.Id;
        var incidentId = created.Ticket.AlertCenterIncidentId!.Value;
        Assert.AreEqual("new", fakeAlert.Incidents[incidentId].Status);

        // 1. Customer follow-up while AlertCenter incident is already "new" must NOT call ReopenAsync.
        var followUpWhileNew = await service.AddCustomerReplyAsync(
            ticketId,
            customer,
            "Adding extra detail before staff replies.",
            nowUtc: t0.AddMinutes(10));
        Assert.IsTrue(followUpWhileNew.Success, followUpWhileNew.Message);
        Assert.IsEmpty(fakeAlert.ReopenedIds, "Customer follow-up on a 'new' incident must not trigger ReopenAsync.");
        Assert.AreEqual("new", fakeAlert.Incidents[incidentId].Status);

        // 2. Staff public reply transitions ticket to WaitingForCustomer and MUST auto-mitigate "new" -> "mitigated".
        var staffReply = await service.AddStaffReplyAsync(
            ticketId,
            admin,
            "Sorry. Currently crypto is not supported yet.",
            isInternalNote: false,
            targetStatus: SupportTicketStatus.WaitingForCustomer,
            nowUtc: t0.AddMinutes(20));
        Assert.IsTrue(staffReply.Success, staffReply.Message);
        Assert.HasCount(1, fakeAlert.MitigatedIds);
        Assert.AreEqual("mitigated", fakeAlert.Incidents[incidentId].Status);

        // 3. A second staff reply while already "mitigated" must NOT call MitigateAsync again.
        var secondStaffReply = await service.AddStaffReplyAsync(
            ticketId,
            admin,
            "Please let us know if you need another payment option.",
            isInternalNote: false,
            targetStatus: SupportTicketStatus.WaitingForCustomer,
            nowUtc: t0.AddMinutes(25));
        Assert.IsTrue(secondStaffReply.Success, secondStaffReply.Message);
        Assert.HasCount(1, fakeAlert.MitigatedIds);

        // 4. Customer follow-up while "mitigated" MUST call ReopenAsync ("mitigated" -> "new").
        var followUpWhileMitigated = await service.AddCustomerReplyAsync(
            ticketId,
            customer,
            "Got it, thanks for clarifying.",
            nowUtc: t0.AddMinutes(30));
        Assert.IsTrue(followUpWhileMitigated.Success, followUpWhileMitigated.Message);
        Assert.HasCount(1, fakeAlert.ReopenedIds);
        Assert.AreEqual("new", fakeAlert.Incidents[incidentId].Status);

        // 5. Legacy "acked" status (case-insensitive) is treated as active:
        //    - Open/follow-up does NOT spuriously reopen;
        //    - InProgress/WaitingForCustomer DOES mitigate.
        fakeAlert.Incidents[incidentId].Status = "ACKED";
        var followUpWhileAcked = await service.AddCustomerReplyAsync(
            ticketId,
            customer,
            "One more question while legacy acked.",
            nowUtc: t0.AddMinutes(35));
        Assert.IsTrue(followUpWhileAcked.Success, followUpWhileAcked.Message);
        Assert.HasCount(1, fakeAlert.ReopenedIds, "Customer follow-up on a legacy 'acked' incident must not trigger ReopenAsync.");

        var statusInProgress = await service.UpdateTicketStatusAsync(
            ticketId,
            SupportTicketStatus.InProgress,
            admin,
            nowUtc: t0.AddMinutes(40));
        Assert.IsTrue(statusInProgress.Success, statusInProgress.Message);
        Assert.HasCount(2, fakeAlert.MitigatedIds);
        Assert.AreEqual("mitigated", fakeAlert.Incidents[incidentId].Status);

        // 6. Staff moves ticket to Closed -> resolves AlertCenter incident ("mitigated" -> "resolved").
        var closedRes = await service.UpdateTicketStatusAsync(
            ticketId,
            SupportTicketStatus.Closed,
            admin,
            nowUtc: t0.AddMinutes(45));
        Assert.IsTrue(closedRes.Success, closedRes.Message);
        Assert.HasCount(1, fakeAlert.ResolvedIds);
        Assert.AreEqual("resolved", fakeAlert.Incidents[incidentId].Status);

        // 7. Re-marking Closed while already "resolved" must NOT call ResolveAsync again.
        var closedAgain = await service.UpdateTicketStatusAsync(
            ticketId,
            SupportTicketStatus.Closed,
            admin,
            nowUtc: t0.AddMinutes(46));
        Assert.IsTrue(closedAgain.Success, closedAgain.Message);
        Assert.HasCount(1, fakeAlert.ResolvedIds);
    }

    [TestMethod]
    public async Task ProAnnualQuotasEnforcedWithoutSameYearStackingAndResetInYear2()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient();
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);
        var userManager = sp.GetRequiredService<UserManager<User>>();
        var db = sp.GetRequiredService<TemplateDbContext>();

        // 1. User without Pro license is rejected.
        var freeEmail = $"free-{Guid.NewGuid():N}@aiursoft.test";
        var freeUser = new User { UserName = freeEmail, Email = freeEmail, DisplayName = "Free User" };
        Assert.IsTrue((await userManager.CreateAsync(freeUser, "Test-Password-123!")).Succeeded);
        var freeResult = await service.CreateTicketAsync(freeUser, "Help", SupportTicketPriority.Standard, "Details");
        Assert.IsFalse(freeResult.Success);

        // 2. Pro user with 1 license in Year 1 gets 4 Urgent tickets.
        var year1Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var proUser = await CreateUserWithActiveProLicenseAsync(sp, "quota-pro", year1Start, licenseCount: 1);
        var t = year1Start.AddDays(15);

        for (var i = 1; i <= 4; i++)
        {
            var r = await service.CreateTicketAsync(proUser, $"Urgent #{i}", SupportTicketPriority.Urgent, "Body", nowUtc: t.AddMinutes(i));
            Assert.IsTrue(r.Success, $"Urgent #{i} should succeed: {r.Message}");
        }

        // 5th Urgent in Year 1 rejected.
        var urgent5 = await service.CreateTicketAsync(proUser, "Urgent #5", SupportTicketPriority.Urgent, "Body", nowUtc: t.AddHours(1));
        Assert.IsFalse(urgent5.Success);

        // Buying a 2nd Pro license during Year 1 extends support to Year 2, but does NOT stack Year 1 quota!
        db.LicenseCodes.Add(new LicenseCode
        {
            Code = $"PRO{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
            Status = LicenseCodeStatus.Issued,
            Channel = LicenseIssueChannel.Website,
            OwnerUserId = proUser.Id,
            IssuedAtUtc = t.AddDays(5),
            BoundAtUtc = t.AddDays(5),
            SupportStartAtUtc = t.AddDays(5),
            SupportExpiresAtUtc = t.AddDays(5).AddYears(1)
        });
        await db.SaveChangesAsync();

        var urgent5AfterSecondLicense = await service.CreateTicketAsync(
            proUser, "Urgent #5 after 2nd license", SupportTicketPriority.Urgent, "Body", nowUtc: t.AddDays(6));
        Assert.IsFalse(urgent5AfterSecondLicense.Success, "Second license in same year must NOT stack annual quota.");

        // 25 Standard tickets in Year 1 succeed; 26th rejected.
        for (var i = 1; i <= 25; i++)
        {
            var r = await service.CreateTicketAsync(proUser, $"Standard #{i}", SupportTicketPriority.Standard, "Body", nowUtc: t.AddDays(10).AddMinutes(i));
            Assert.IsTrue(r.Success, $"Standard #{i} should succeed: {r.Message}");
        }

        var std26 = await service.CreateTicketAsync(proUser, "Standard #26", SupportTicketPriority.Standard, "Body", nowUtc: t.AddDays(11));
        Assert.IsFalse(std26.Success);

        // Year 2 (after year1Start + 1 year): fresh quota unlocks!
        var year2Time = year1Start.AddYears(1).AddDays(2);
        var year2Quota = await service.CalculateSupportQuotaAsync(proUser.Id, year2Time);
        Assert.IsTrue(year2Quota.HasActiveSupport);
        Assert.AreEqual(4, year2Quota.UrgentRemaining);
        Assert.AreEqual(25, year2Quota.StandardRemaining);

        var year2Urgent = await service.CreateTicketAsync(proUser, "Year 2 Urgent #1", SupportTicketPriority.Urgent, "Body", nowUtc: year2Time);
        Assert.IsTrue(year2Urgent.Success, year2Urgent.Message);
    }

    [TestMethod]
    public async Task AlertCenterOutageDoesNotLoseTicketAndBackgroundSweepSelfHeals()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient { ThrowOnCreate = true };
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);

        var t0 = new DateTime(2026, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        var customer = await CreateUserWithActiveProLicenseAsync(sp, "outage", t0.AddDays(-1));

        var createRes = await service.CreateTicketAsync(
            customer,
            "Installer crash on NVMe RAID",
            SupportTicketPriority.Urgent,
            "Crash right after partition step.",
            nowUtc: t0);

        Assert.IsTrue(createRes.Success);
        var ticket = createRes.Ticket!;
        Assert.IsNull(ticket.AlertCenterIncidentId);
        Assert.IsNotNull(ticket.AlertCenterLastError);
        Assert.IsEmpty(fakeAlert.Incidents);

        // AlertCenter recovers 9 hours later -> sweep escalates sev2 -> sev1 AND creates incident directly at sev1!
        fakeAlert.ThrowOnCreate = false;
        var sweep = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(9));
        Assert.AreEqual(1, sweep.EscalatedCount);
        Assert.AreEqual(1, sweep.PendingIncidentCreationsSucceeded);
        Assert.AreEqual(0, sweep.SyncFailureCount);

        var db = sp.GetRequiredService<TemplateDbContext>();
        var healed = await db.SupportTickets.AsNoTracking().FirstAsync(t => t.Id == ticket.Id);
        Assert.IsNotNull(healed.AlertCenterIncidentId);
        Assert.IsNull(healed.AlertCenterLastError);
        Assert.AreEqual(SupportTicket.Sev1, healed.AlertCenterLevel);
        Assert.AreEqual(SupportTicket.Sev1, fakeAlert.Incidents[healed.AlertCenterIncidentId.Value].Level);
    }

    [TestMethod]
    public async Task EndToEndHttpPermissionsOwnershipAndInternalNoteIsolation()
    {
        // 1. Register Customer A and grant an active Pro license.
        var (customerAEmail, _) = await RegisterAndLoginAsync();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var customerA = await db.Users.FirstAsync(u => u.Email == customerAEmail);
            db.LicenseCodes.Add(new LicenseCode
            {
                Code = $"HTTP{Guid.NewGuid():N}"[..20].ToUpperInvariant(),
                Status = LicenseCodeStatus.Issued,
                Channel = LicenseIssueChannel.Website,
                OwnerUserId = customerA.Id,
                IssuedAtUtc = DateTime.UtcNow.AddDays(-2),
                BoundAtUtc = DateTime.UtcNow.AddDays(-2),
                SupportStartAtUtc = DateTime.UtcNow.AddDays(-2),
                SupportExpiresAtUtc = DateTime.UtcNow.AddDays(-2).AddYears(1)
            });
            await db.SaveChangesAsync();
        }

        // Customer A cannot access SupportAdmin.
        var forbiddenAdmin = await Http.GetAsync("/SupportAdmin/Index");
        Assert.IsTrue(
            forbiddenAdmin.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Found,
            $"Unexpected status for non-admin accessing SupportAdmin: {forbiddenAdmin.StatusCode}");

        // Customer A creates a ticket via HTTP POST /MySupport/Create.
        var createResp = await PostForm("/MySupport/Create", new Dictionary<string, string>
        {
            ["Subject"] = "HTTP E2E Support Test",
            ["Priority"] = ((int)SupportTicketPriority.Urgent).ToString(),
            ["SystemVersion"] = "AnduinOS 2.0 Pro",
            ["Content"] = "End to end integration test body."
        });
        Assert.AreEqual(HttpStatusCode.Found, createResp.StatusCode);
        var detailsLocation = createResp.Headers.Location?.OriginalString ?? string.Empty;
        Assert.Contains("/MySupport/Details/", detailsLocation);

        int ticketId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var created = await db.SupportTickets.FirstAsync(t => t.Subject == "HTTP E2E Support Test");
            ticketId = created.Id;
            Assert.AreEqual(SupportTicket.Sev2, created.AlertCenterLevel);
        }

        // Verify path traversal / invalid attachment path is rejected on Reply.
        var badAttachmentResp = await PostForm($"/MySupport/Reply/{ticketId}", new Dictionary<string, string>
        {
            ["replyContent"] = "Trying bad attachment",
            ["attachmentPath"] = "../etc/passwd"
        }, tokenUrl: $"/MySupport/Details/{ticketId}");
        Assert.AreEqual(HttpStatusCode.Found, badAttachmentResp.StatusCode);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var msgCount = await db.SupportTicketMessages.CountAsync(m => m.SupportTicketId == ticketId);
            Assert.AreEqual(1, msgCount, "Invalid attachment path must be rejected.");
        }

        // 2. Switch to Admin -> view SupportAdmin/Index, Details, post an Internal Note & Public Reply.
        await LoginAsAdmin();
        var adminQueueResp = await Http.GetAsync("/SupportAdmin/Index");
        Assert.AreEqual(HttpStatusCode.OK, adminQueueResp.StatusCode);
        var adminQueueHtml = await adminQueueResp.Content.ReadAsStringAsync();
        Assert.Contains("HTTP E2E Support Test", adminQueueHtml);

        const string secretInternalText = "SECRET_INTERNAL_STAFF_NOTE_98765";
        var noteResp = await PostForm($"/SupportAdmin/Reply/{ticketId}", new Dictionary<string, string>
        {
            ["replyContent"] = secretInternalText,
            ["isInternalNote"] = "true"
        }, tokenUrl: $"/SupportAdmin/Details/{ticketId}");
        Assert.AreEqual(HttpStatusCode.Found, noteResp.StatusCode);

        var adminDetailsHtml = await (await Http.GetAsync($"/SupportAdmin/Details/{ticketId}")).Content.ReadAsStringAsync();
        Assert.Contains(secretInternalText, adminDetailsHtml);

        // 3. Switch back to Customer A -> must NOT see internal note!
        var loginAResp = await PostForm("/Account/Login", new Dictionary<string, string>
        {
            ["EmailOrUserName"] = customerAEmail,
            ["Password"] = "Test-Password-123"
        });
        Assert.AreEqual(HttpStatusCode.Found, loginAResp.StatusCode);

        var customerDetailsResp = await Http.GetAsync($"/MySupport/Details/{ticketId}");
        Assert.AreEqual(HttpStatusCode.OK, customerDetailsResp.StatusCode);
        var customerDetailsHtml = await customerDetailsResp.Content.ReadAsStringAsync();
        Assert.Contains("End to end integration test body.", customerDetailsHtml);
        Assert.DoesNotContain(secretInternalText, customerDetailsHtml);

        // 4. Register Customer B -> must get 404 NotFound when attempting to view Customer A's ticket!
        await RegisterAndLoginAsync();
        var customerBResp = await Http.GetAsync($"/MySupport/Details/{ticketId}");
        Assert.AreEqual(HttpStatusCode.NotFound, customerBResp.StatusCode);
    }

    [TestMethod]
    public async Task CrossUserVaultAttachmentTheftIsBlockedByPerUserSubfolderIsolation()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient();
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);
        var storage = sp.GetRequiredService<StorageService>();
        var db = sp.GetRequiredService<TemplateDbContext>();

        var now = new DateTime(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc);
        var userA = await CreateUserWithActiveProLicenseAsync(sp, "vault-owner-a", now.AddDays(-2));
        var userB = await CreateUserWithActiveProLicenseAsync(sp, "vault-attacker-b", now.AddDays(-2));
        var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

        // Save private vault files into User A's folder, User B's folder, legacy shared root, and Staff folder.
        var userAPath = await SaveVaultTextAsync(storage, $"{SupportTicketService.GetUserAttachmentSubfolder(userA.Id)}/secret-journal.log", "USER_A_PRIVATE_DIAGNOSTICS");
        var userBPath = await SaveVaultTextAsync(storage, $"{SupportTicketService.GetUserAttachmentSubfolder(userB.Id)}/own-log.log", "USER_B_OWN_DIAGNOSTICS");
        var sharedRootPath = await SaveVaultTextAsync(storage, $"{SupportTicketService.AttachmentSubfolder}/legacy-shared.log", "LEGACY_SHARED_FILE");
        var staffPath = await SaveVaultTextAsync(storage, $"{SupportTicketService.GetStaffAttachmentSubfolder(admin.Id)}/patch-notes.txt", "STAFF_PATCH");

        // User A can attach their own private file.
        var userATicket = await service.CreateTicketAsync(
            userA,
            "My private diagnostics",
            SupportTicketPriority.Standard,
            "Attached my journalctl output.",
            attachmentPath: userAPath,
            nowUtc: now);
        Assert.IsTrue(userATicket.Success, userATicket.Message);

        // User B CANNOT steal User A's attachment on ticket creation.
        var theftOnCreate = await service.CreateTicketAsync(
            userB,
            "Attempt cross-user attachment theft",
            SupportTicketPriority.Standard,
            "Trying to reference User A's file.",
            attachmentPath: userAPath,
            nowUtc: now);
        Assert.IsFalse(theftOnCreate.Success);
        Assert.AreEqual(SupportOperationCode.InvalidAttachmentPath, theftOnCreate.Code);

        // User B CANNOT attach files from the legacy shared root or via path traversal.
        var legacyRootAttempt = await service.CreateTicketAsync(
            userB,
            "Attempt legacy root attachment",
            SupportTicketPriority.Standard,
            "Trying legacy root.",
            attachmentPath: sharedRootPath,
            nowUtc: now);
        Assert.IsFalse(legacyRootAttempt.Success);
        Assert.AreEqual(SupportOperationCode.InvalidAttachmentPath, legacyRootAttempt.Code);

        var traversalAttempt = await service.CreateTicketAsync(
            userB,
            "Attempt path traversal",
            SupportTicketPriority.Standard,
            "Trying .. traversal.",
            attachmentPath: $"{SupportTicketService.GetUserAttachmentSubfolder(userB.Id)}/../{userA.Id}/secret-journal.log",
            nowUtc: now);
        Assert.IsFalse(traversalAttempt.Success);
        Assert.AreEqual(SupportOperationCode.InvalidAttachmentPath, traversalAttempt.Code);

        // User B CAN create a ticket with their own file, but CANNOT steal User A's file on Reply.
        var userBTicket = await service.CreateTicketAsync(
            userB,
            "Legitimate User B ticket",
            SupportTicketPriority.Standard,
            "My own log attached.",
            attachmentPath: userBPath,
            nowUtc: now);
        Assert.IsTrue(userBTicket.Success, userBTicket.Message);

        var theftOnReply = await service.AddCustomerReplyAsync(
            userBTicket.Ticket!.Id,
            userB,
            "Follow-up trying to steal User A's vault file.",
            attachmentPath: userAPath,
            nowUtc: now.AddMinutes(5));
        Assert.IsFalse(theftOnReply.Success);
        Assert.AreEqual(SupportOperationCode.InvalidAttachmentPath, theftOnReply.Code);

        // Staff CAN attach a file from their own staff subfolder, and CANNOT reference a customer's subfolder directly.
        var staffBadPath = await service.AddStaffReplyAsync(
            userBTicket.Ticket.Id,
            admin,
            "Wrong subfolder.",
            isInternalNote: false,
            attachmentPath: userAPath,
            nowUtc: now.AddMinutes(10));
        Assert.IsFalse(staffBadPath.Success);

        var staffReply = await service.AddStaffReplyAsync(
            userBTicket.Ticket.Id,
            admin,
            "Here is the patch.",
            isInternalNote: false,
            attachmentPath: staffPath,
            nowUtc: now.AddMinutes(11));
        Assert.IsTrue(staffReply.Success, staffReply.Message);
    }

    [TestMethod]
    public async Task BillingTicket_AllowedForZeroLicenseUser_ForcedStandardSev3_NeverEscalates_AndIncludesStructuredOrderLookup()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient();
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);
        var userManager = sp.GetRequiredService<UserManager<User>>();
        var db = sp.GetRequiredService<TemplateDbContext>();

        var email = $"zero-lic-{Guid.NewGuid():N}@aiursoft.test";
        var user = new User { UserName = email, Email = email, DisplayName = "Zero License Buyer" };
        Assert.IsTrue((await userManager.CreateAsync(user, "Test-Password-123!")).Succeeded);

        var t0 = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

        // 0-license user CANNOT bypass into Technical category.
        var forgedTech = await service.CreateTicketAsync(
            customer: user,
            subject: "Forged technical",
            priority: SupportTicketPriority.Urgent,
            content: "Trying to bypass Pro check.",
            nowUtc: t0,
            category: SupportTicketCategory.Technical);
        Assert.IsFalse(forgedTech.Success);
        Assert.AreEqual(SupportOperationCode.SupportNotActive, forgedTech.Code);

        // Invalid checkout email rejected.
        var badEmail = await service.CreateTicketAsync(
            customer: user,
            subject: "Lost code",
            priority: SupportTicketPriority.Standard,
            content: "Body",
            nowUtc: t0,
            category: SupportTicketCategory.BillingAndAccount,
            checkoutEmail: "not-an-email");
        Assert.IsFalse(badEmail.Success);
        Assert.AreEqual(SupportOperationCode.CheckoutEmailInvalid, badEmail.Code);

        // Valid Billing ticket with attempted Urgent priority -> forced to Standard / sev3!
        var created = await service.CreateTicketAsync(
            customer: user,
            subject: "Missing activation code after PayPal payment",
            priority: SupportTicketPriority.Urgent,
            content: "Paid on Dec 24 but my account shows 0 licenses.",
            nowUtc: t0,
            category: SupportTicketCategory.BillingAndAccount,
            orderTransactionId: "txn_01makncf74smm4psmbh26cqncc",
            checkoutEmail: "maluiluison@gmail.com",
            deviceOrCodeHint: "6T0E7");

        Assert.IsTrue(created.Success, created.Message);
        var ticket = created.Ticket!;
        Assert.AreEqual(SupportTicketCategory.BillingAndAccount, ticket.Category);
        Assert.AreEqual(SupportTicketPriority.Standard, ticket.Priority);
        Assert.AreEqual(SupportTicket.Sev3, ticket.AlertCenterLevel);
        Assert.AreEqual("txn_01makncf74smm4psmbh26cqncc", ticket.OrderTransactionId);
        Assert.AreEqual("maluiluison@gmail.com", ticket.CheckoutEmail);
        Assert.AreEqual("6T0E7", ticket.DeviceOrCodeHint);
        Assert.IsNotNull(ticket.AlertCenterIncidentId);

        var incident = fakeAlert.Incidents[ticket.AlertCenterIncidentId.Value];
        Assert.Contains("[Billing]", incident.Title);
        Assert.AreEqual(SupportTicket.Sev3, incident.Level);
        Assert.Contains("txn_01makncf74smm4psmbh26cqncc", incident.Content);
        Assert.Contains("maluiluison@gmail.com", incident.Content);
        Assert.Contains("6T0E7", incident.Content);
        Assert.Contains("https://license.example.test/CommerceAdmin/Index?searchQuery=txn_01makncf74smm4psmbh26cqncc", incident.Content);

        // 12 hours later: Billing ticket MUST NOT auto-escalate!
        var sweep = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(12));
        Assert.AreEqual(0, sweep.EscalatedCount);
        var refreshed = await db.SupportTickets.AsNoTracking().FirstAsync(t => t.Id == ticket.Id);
        Assert.AreEqual(SupportTicket.Sev3, refreshed.AlertCenterLevel);
        Assert.IsFalse(refreshed.IsEscalated);
        Assert.AreEqual(SupportTicket.Sev3, incident.Level);

        // Outage self-heal still creates missing Billing incident at sev3.
        fakeAlert.ThrowOnCreate = true;
        var outageCreated = await service.CreateTicketAsync(
            customer: user,
            subject: "Invoice question",
            priority: SupportTicketPriority.Standard,
            content: "Need PDF invoice.",
            nowUtc: t0.AddHours(1),
            category: SupportTicketCategory.BillingAndAccount);
        Assert.IsTrue(outageCreated.Success, outageCreated.Message);
        Assert.IsNull(outageCreated.Ticket!.AlertCenterIncidentId);

        fakeAlert.ThrowOnCreate = false;
        var healSweep = await service.ProcessEscalationsAndPendingSyncsAsync(t0.AddHours(13));
        Assert.AreEqual(0, healSweep.EscalatedCount);
        Assert.AreEqual(1, healSweep.PendingIncidentCreationsSucceeded);
        var healed = await db.SupportTickets.AsNoTracking().FirstAsync(t => t.Id == outageCreated.Ticket.Id);
        Assert.IsNotNull(healed.AlertCenterIncidentId);
        Assert.AreEqual(SupportTicket.Sev3, healed.AlertCenterLevel);
        Assert.AreEqual(SupportTicket.Sev3, fakeAlert.Incidents[healed.AlertCenterIncidentId.Value].Level);
    }

    [TestMethod]
    public async Task BillingTicket_EnforcesMax2OpenAndMax4PerMonthAndDoesNotConsumeProQuota()
    {
        using var scope = Server!.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fakeAlert = new FakeSupportAlertCenterClient();
        var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);
        var userManager = sp.GetRequiredService<UserManager<User>>();

        var email = $"billing-cap-{Guid.NewGuid():N}@aiursoft.test";
        var user = new User { UserName = email, Email = email, DisplayName = "Billing Cap User" };
        Assert.IsTrue((await userManager.CreateAsync(user, "Test-Password-123!")).Succeeded);

        var t0 = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);

        // Open #1 and #2 succeed.
        var b1 = await service.CreateTicketAsync(user, "Billing #1", SupportTicketPriority.Standard, "Body", nowUtc: t0, category: SupportTicketCategory.BillingAndAccount);
        var b2 = await service.CreateTicketAsync(user, "Billing #2", SupportTicketPriority.Standard, "Body", nowUtc: t0.AddMinutes(5), category: SupportTicketCategory.BillingAndAccount);
        Assert.IsTrue(b1.Success, b1.Message);
        Assert.IsTrue(b2.Success, b2.Message);

        // 3rd simultaneous open Billing ticket blocked by max 2 open limit.
        var b3Blocked = await service.CreateTicketAsync(user, "Billing #3 blocked", SupportTicketPriority.Standard, "Body", nowUtc: t0.AddMinutes(10), category: SupportTicketCategory.BillingAndAccount);
        Assert.IsFalse(b3Blocked.Success);
        Assert.AreEqual(SupportOperationCode.BillingOpenLimitExceeded, b3Blocked.Code);
        Assert.AreEqual(2, b3Blocked.Limit);

        // Resolve #1 and #2 -> #3 and #4 in same UTC month succeed.
        Assert.IsTrue((await service.ResolveByCustomerAsync(b1.Ticket!.Id, user, t0.AddMinutes(15))).Success);
        Assert.IsTrue((await service.ResolveByCustomerAsync(b2.Ticket!.Id, user, t0.AddMinutes(16))).Success);

        var b3 = await service.CreateTicketAsync(user, "Billing #3", SupportTicketPriority.Standard, "Body", nowUtc: t0.AddMinutes(20), category: SupportTicketCategory.BillingAndAccount);
        var b4 = await service.CreateTicketAsync(user, "Billing #4", SupportTicketPriority.Standard, "Body", nowUtc: t0.AddMinutes(25), category: SupportTicketCategory.BillingAndAccount);
        Assert.IsTrue(b3.Success, b3.Message);
        Assert.IsTrue(b4.Success, b4.Message);

        // Resolve #3 and #4 -> #5 in SAME UTC month blocked by max 4/month limit!
        Assert.IsTrue((await service.ResolveByCustomerAsync(b3.Ticket!.Id, user, t0.AddMinutes(30))).Success);
        Assert.IsTrue((await service.ResolveByCustomerAsync(b4.Ticket!.Id, user, t0.AddMinutes(31))).Success);

        var b5Blocked = await service.CreateTicketAsync(user, "Billing #5 blocked", SupportTicketPriority.Standard, "Body", nowUtc: t0.AddMinutes(35), category: SupportTicketCategory.BillingAndAccount);
        Assert.IsFalse(b5Blocked.Success);
        Assert.AreEqual(SupportOperationCode.BillingMonthlyQuotaExceeded, b5Blocked.Code);
        Assert.AreEqual(4, b5Blocked.Limit);

        // 1st of next UTC month -> resets cleanly to 4 remaining!
        var nextMonth = new DateTime(2027, 1, 1, 0, 1, 0, DateTimeKind.Utc);
        var nextMonthQuota = await service.CalculateSupportQuotaAsync(user.Id, nextMonth);
        Assert.AreEqual(0, nextMonthQuota.BillingMonthlyUsed);
        Assert.AreEqual(4, nextMonthQuota.BillingMonthlyRemaining);
        Assert.AreEqual(0, nextMonthQuota.BillingOpenCount);
        Assert.IsTrue(nextMonthQuota.CanSubmitBillingTicket);

        var jan1 = await service.CreateTicketAsync(user, "Jan Billing #1", SupportTicketPriority.Standard, "Body", nowUtc: nextMonth, category: SupportTicketCategory.BillingAndAccount);
        Assert.IsTrue(jan1.Success, jan1.Message);

        // Pro user creating Billing tickets does NOT consume Pro Urgent/Standard annual quota.
        var proUser = await CreateUserWithActiveProLicenseAsync(sp, "pro-billing-iso", t0.AddDays(-2));
        Assert.IsTrue((await service.CreateTicketAsync(proUser, "Pro Billing #1", SupportTicketPriority.Urgent, "Invoice", nowUtc: t0, category: SupportTicketCategory.BillingAndAccount)).Success);
        Assert.IsTrue((await service.CreateTicketAsync(proUser, "Pro Billing #2", SupportTicketPriority.Standard, "Refund policy", nowUtc: t0.AddMinutes(1), category: SupportTicketCategory.BillingAndAccount)).Success);
        var proQuota = await service.CalculateSupportQuotaAsync(proUser.Id, t0.AddMinutes(2));
        Assert.AreEqual(0, proQuota.UrgentUsed);
        Assert.AreEqual(0, proQuota.StandardUsed);
        Assert.AreEqual(4, proQuota.UrgentRemaining);
        Assert.AreEqual(25, proQuota.StandardRemaining);
        Assert.AreEqual(2, proQuota.BillingMonthlyUsed);
        Assert.AreEqual(2, proQuota.BillingMonthlyRemaining);
        Assert.AreEqual(2, proQuota.BillingOpenCount);
    }

    [TestMethod]
    public async Task BillingTicket_EndToEndHttp_ZeroLicenseFlowAndSupportAdminLookup()
    {
        // 1. Anonymous /Account/Login includes fallback mailto link.
        var loginPageHtml = await (await Http.GetAsync("/Account/Login")).Content.ReadAsStringAsync();
        Assert.Contains("<!--email_off--><a href=\"mailto:support@aiursoft.com", loginPageHtml);

        // 2. Register 0-license user.
        await RegisterAndLoginAsync();

        var indexResp = await Http.GetAsync("/MySupport");
        Assert.AreEqual(HttpStatusCode.OK, indexResp.StatusCode);
        var indexHtml = await indexResp.Content.ReadAsStringAsync();
        Assert.Contains("Billing & Account Support", indexHtml);
        Assert.Contains("4 / 4", indexHtml);
        Assert.Contains("Open Billing & Account Ticket", indexHtml);

        // Legacy query URL redirects cleanly to the dedicated CreateBilling page.
        var legacyRedirectResp = await Http.GetAsync("/MySupport/Create?category=BillingAndAccount");
        Assert.AreEqual(HttpStatusCode.Found, legacyRedirectResp.StatusCode);
        Assert.AreEqual("/MySupport/CreateBilling", legacyRedirectResp.Headers.Location?.OriginalString);

        var createBillingGetResp = await Http.GetAsync("/MySupport/CreateBilling");
        Assert.AreEqual(HttpStatusCode.OK, createBillingGetResp.StatusCode);
        var createBillingHtml = await createBillingGetResp.Content.ReadAsStringAsync();
        Assert.Contains("New Billing & Account Ticket", createBillingHtml);
        Assert.DoesNotContain("All Accounts", createBillingHtml);

        // Technical ticket POST by 0-license user is rejected. (The gate page has no form, so obtain an anti-CSRF token from CreateBilling.)
        var forgedResp = await PostForm("/MySupport/Create", new Dictionary<string, string>
        {
            ["Subject"] = "Should Be Blocked Tech Ticket",
            ["Priority"] = ((int)SupportTicketPriority.Urgent).ToString(),
            ["Content"] = "Attempting to bypass Pro check."
        }, tokenUrl: "/MySupport/CreateBilling");
        Assert.AreEqual(HttpStatusCode.OK, forgedResp.StatusCode);
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.IsFalse(await db.SupportTickets.AnyAsync(t => t.Subject == "Should Be Blocked Tech Ticket"));
        }

        // Valid Billing ticket POST on /MySupport/CreateBilling creates Standard/sev3 ticket.
        var billingResp = await PostForm("/MySupport/CreateBilling", new Dictionary<string, string>
        {
            ["Subject"] = "HTTP Billing Ticket 2790",
            ["OrderTransactionId"] = "txn_http_2790",
            ["CheckoutEmail"] = "buyer.http@example.com",
            ["DeviceOrCodeHint"] = "9F2K1",
            ["Content"] = "Please help locate my guest order."
        }, tokenUrl: "/MySupport/CreateBilling");
        Assert.AreEqual(HttpStatusCode.Found, billingResp.StatusCode);
        var detailsUrl = billingResp.Headers.Location?.OriginalString ?? string.Empty;
        Assert.Contains("/MySupport/Details/", detailsUrl);

        var detailsHtml = await (await Http.GetAsync(detailsUrl)).Content.ReadAsStringAsync();
        Assert.Contains("txn_http_2790", detailsHtml);
        Assert.Contains("buyer.http@example.com", detailsHtml);
        Assert.Contains("9F2K1", detailsHtml);

        int ticketId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var saved = await db.SupportTickets.SingleAsync(t => t.OrderTransactionId == "txn_http_2790");
            ticketId = saved.Id;
            Assert.AreEqual(SupportTicketCategory.BillingAndAccount, saved.Category);
            Assert.AreEqual(SupportTicketPriority.Standard, saved.Priority);
            Assert.AreEqual(SupportTicket.Sev3, saved.AlertCenterLevel);
        }

        // 3. Admin filters SupportAdmin queue by Billing & Account and searches by txn ID.
        await LoginAsAdmin();
        var queueHtml = await (await Http.GetAsync("/SupportAdmin/Index?categoryFilter=1&searchQuery=txn_http_2790")).Content.ReadAsStringAsync();
        Assert.Contains("HTTP Billing Ticket 2790", queueHtml);
        Assert.Contains("txn_http_2790", queueHtml);
        Assert.Contains("No auto-escalation", queueHtml);

        var adminDetailsHtml = await (await Http.GetAsync($"/SupportAdmin/Details/{ticketId}")).Content.ReadAsStringAsync();
        Assert.Contains("Fixed sev3 (No auto-escalation)", adminDetailsHtml);
        Assert.Contains("txn_http_2790", adminDetailsHtml);
        Assert.Contains("/CommerceAdmin?searchQuery=txn_http_2790", adminDetailsHtml);
    }

    [TestMethod]
    public async Task SupportAdminIndex_SortsByUpdatedAtUtcDescendingAcrossRepliesStatusesAndFilters()
    {
        var t0 = new DateTime(2027, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        int olderTicketId;
        int newerUrgentTicketId;
        int staffRepliedTicketId;
        int tieOlderId;
        int tieNewerId;

        using (var scope = Server!.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var fakeAlert = new FakeSupportAlertCenterClient();
            var service = CreateServiceWithFakeAlertCenter(sp, fakeAlert);
            var db = sp.GetRequiredService<TemplateDbContext>();
            var customer = await CreateUserWithActiveProLicenseAsync(sp, "sort-queue", t0.AddDays(-5));
            var admin = await db.Users.FirstAsync(u => u.Email == "admin@default.com");

            // 1. Oldest ticket (created at t0, Standard)
            var tOlder = await service.CreateTicketAsync(
                customer, "SORT_TICKET_OLDER_REPLIED", SupportTicketPriority.Standard, "Initial old ticket.", nowUtc: t0);
            Assert.IsTrue(tOlder.Success);
            olderTicketId = tOlder.Ticket!.Id;

            // 2. Newer Urgent ticket created at t0 + 2h (and even escalated at t0 + 3h)
            var tNewer = await service.CreateTicketAsync(
                customer, "SORT_TICKET_NEWER_URGENT", SupportTicketPriority.Urgent, "Newer urgent ticket.", nowUtc: t0.AddHours(2));
            Assert.IsTrue(tNewer.Success);
            newerUrgentTicketId = tNewer.Ticket!.Id;

            // 3. Another older ticket created at t0 + 1h that receives a staff reply (status -> WaitingForCustomer) at t0 + 6h
            var tStaff = await service.CreateTicketAsync(
                customer, "SORT_TICKET_STAFF_REPLIED", SupportTicketPriority.Standard, "Ticket answered by staff.", nowUtc: t0.AddHours(1));
            Assert.IsTrue(tStaff.Success);
            staffRepliedTicketId = tStaff.Ticket!.Id;

            // 4. Two tickets with identical UpdatedAtUtc (t0 + 1.5h) to verify deterministic Id DESC tie-breaking
            var tieTime = t0.AddMinutes(90);
            var tTie1 = await service.CreateTicketAsync(
                customer, "SORT_TICKET_TIE_FIRST", SupportTicketPriority.Standard, "Tie 1.", nowUtc: tieTime);
            var tTie2 = await service.CreateTicketAsync(
                customer, "SORT_TICKET_TIE_SECOND", SupportTicketPriority.Standard, "Tie 2.", nowUtc: tieTime);
            Assert.IsTrue(tTie1.Success);
            Assert.IsTrue(tTie2.Success);
            tieOlderId = tTie1.Ticket!.Id;
            tieNewerId = tTie2.Ticket!.Id;
            Assert.IsTrue(tieNewerId > tieOlderId);

            // Customer replies to the oldest ticket at t0 + 5h -> must jump ahead of newer urgent ticket!
            var customerReply = await service.AddCustomerReplyAsync(
                olderTicketId, customer, "Customer follow-up bumps UpdatedAtUtc.", nowUtc: t0.AddHours(5));
            Assert.IsTrue(customerReply.Success);

            // Staff replies to tStaff at t0 + 6h (status becomes WaitingForCustomer) -> must rank #1 overall!
            var staffReply = await service.AddStaffReplyAsync(
                staffRepliedTicketId,
                admin,
                "Staff reply bumps UpdatedAtUtc.",
                isInternalNote: false,
                targetStatus: SupportTicketStatus.WaitingForCustomer,
                nowUtc: t0.AddHours(6));
            Assert.IsTrue(staffReply.Success);

            // Even mark newerUrgentTicket as escalated without touching its UpdatedAtUtc (remains t0 + 2h)
            var newerRow = await db.SupportTickets.FirstAsync(t => t.Id == newerUrgentTicketId);
            newerRow.IsEscalated = true;
            await db.SaveChangesAsync();
        }

        await LoginAsAdmin();

        // Unfiltered /SupportAdmin/Index must sort strictly by UpdatedAtUtc DESC, then Id DESC:
        // SORT_TICKET_STAFF_REPLIED (t0+6h) > SORT_TICKET_OLDER_REPLIED (t0+5h) > SORT_TICKET_NEWER_URGENT (t0+2h)
        // > SORT_TICKET_TIE_SECOND (t0+1.5h, higher Id) > SORT_TICKET_TIE_FIRST (t0+1.5h, lower Id)
        var allHtml = await (await Http.GetAsync("/SupportAdmin/Index")).Content.ReadAsStringAsync();
        var idxStaff = allHtml.IndexOf("SORT_TICKET_STAFF_REPLIED", StringComparison.Ordinal);
        var idxOlder = allHtml.IndexOf("SORT_TICKET_OLDER_REPLIED", StringComparison.Ordinal);
        var idxNewer = allHtml.IndexOf("SORT_TICKET_NEWER_URGENT", StringComparison.Ordinal);
        var idxTieSecond = allHtml.IndexOf("SORT_TICKET_TIE_SECOND", StringComparison.Ordinal);
        var idxTieFirst = allHtml.IndexOf("SORT_TICKET_TIE_FIRST", StringComparison.Ordinal);

        Assert.IsTrue(idxStaff >= 0 && idxOlder >= 0 && idxNewer >= 0 && idxTieSecond >= 0 && idxTieFirst >= 0,
            "All test tickets must appear on /SupportAdmin/Index.");
        Assert.IsTrue(idxStaff < idxOlder, "Most recently updated ticket (staff reply t0+6h) must appear before t0+5h.");
        Assert.IsTrue(idxOlder < idxNewer, "Older ticket updated by customer reply (t0+5h) must appear before newer urgent ticket (t0+2h).");
        Assert.IsTrue(idxNewer < idxTieSecond, "Newer ticket (t0+2h) must appear before tie tickets (t0+1.5h).");
        Assert.IsTrue(idxTieSecond < idxTieFirst, "Equal UpdatedAtUtc tickets must tie-break deterministically by Id DESC.");

        // Under Status=Open filter, SORT_TICKET_OLDER_REPLIED (t0+5h) must still precede SORT_TICKET_NEWER_URGENT (t0+2h)
        var openHtml = await (await Http.GetAsync($"/SupportAdmin/Index?statusFilter={(int)SupportTicketStatus.Open}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("SORT_TICKET_STAFF_REPLIED", openHtml);
        var openIdxOlder = openHtml.IndexOf("SORT_TICKET_OLDER_REPLIED", StringComparison.Ordinal);
        var openIdxNewer = openHtml.IndexOf("SORT_TICKET_NEWER_URGENT", StringComparison.Ordinal);
        Assert.IsTrue(openIdxOlder >= 0 && openIdxNewer >= 0);
        Assert.IsTrue(openIdxOlder < openIdxNewer, "Status-filtered queue must preserve UpdatedAtUtc DESC ordering.");
    }

    private static async Task<string> SaveVaultTextAsync(StorageService storage, string logicalPath, string content)
    {
        await using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content));
        return await storage.SaveFromStream(logicalPath, stream, isVault: true);
    }
}
