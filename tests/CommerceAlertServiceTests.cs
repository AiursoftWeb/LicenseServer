using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.LicenseServer.Services.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public class CommerceAlertServiceTests
{
    private sealed class CapturingAlertCenterClient(bool configured = true)
        : ISupportAlertCenterClient
    {
        public List<CreateIncidentRequest> CreatedRequests { get; } = [];
        public Exception? CreateFailure { get; init; }

        public Task<bool> IsConfiguredAsync() => Task.FromResult(configured);

        public Task<string?> BuildTicketInvestigateUrlAsync(int ticketId) =>
            Task.FromResult<string?>($"https://licenses.anduinos.com/SupportAdmin/Details/{ticketId}");

        public Task<string?> BuildIncidentUrlAsync(Guid incidentId) =>
            Task.FromResult<string?>($"https://alertcenter.aiursoft.com/Incidents/Details/{incidentId}");

        public Task<CreateIncidentResponse> CreateIncidentAsync(CreateIncidentRequest request)
        {
            if (CreateFailure is not null)
            {
                throw CreateFailure;
            }

            CreatedRequests.Add(request);
            return Task.FromResult(new CreateIncidentResponse { IncidentId = Guid.NewGuid() });
        }

        public Task<GetIncidentResponse> GetIncidentAsync(Guid incidentId) =>
            throw new NotSupportedException();

        public Task<CreateIncidentCommentResponse> CreateCommentAsync(Guid incidentId, CreateIncidentCommentRequest request) =>
            throw new NotSupportedException();

        public Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid incidentId, ChangeIncidentSeverityRequest request) =>
            throw new NotSupportedException();

        public Task<MitigateIncidentResponse> MitigateAsync(Guid incidentId, MitigateIncidentRequest request) =>
            throw new NotSupportedException();

        public Task<ResolveIncidentResponse> ResolveAsync(Guid incidentId, ResolveIncidentRequest request) =>
            throw new NotSupportedException();

        public Task<ReopenIncidentResponse> ReopenAsync(Guid incidentId, ReopenIncidentRequest request) =>
            throw new NotSupportedException();
    }

    private sealed class StubAlertCenterSettingsProvider(string publicBaseUrl = "https://licenses.anduinos.com")
        : IAlertCenterSettingsProvider
    {
        public Task<AlertCenterSettings> GetAsync() =>
            Task.FromResult(new AlertCenterSettings(
                Enabled: true,
                Endpoint: "https://alertcenter.aiursoft.com",
                ApiKey: "test-key",
                PublicBaseUrl: publicBaseUrl,
                EscalationHours: 24.0));
    }

    private static CommerceOrderAlertSnapshot CreateSnapshot(CommerceEnvironment env, int orderId = 42, string txId = "txn_live_001") =>
        new(
            OrderId: orderId,
            Environment: env,
            ProviderTransactionId: txId,
            CustomerEmail: "buyer@example.com",
            Quantity: 1,
            TotalMinor: 2900,
            CurrencyCode: "USD",
            OccurredAtUtc: new DateTime(2026, 12, 25, 16, 0, 0, DateTimeKind.Utc));

    [TestMethod]
    public async Task LiveFulfillmentFailed_CreatesSev2AlertWithDeterministicReportId()
    {
        var client = new CapturingAlertCenterClient();
        var service = new CommerceAlertService(client, new StubAlertCenterSettingsProvider(), NullLogger<CommerceAlertService>.Instance);
        var snapshot = CreateSnapshot(CommerceEnvironment.Live, orderId: 101, txId: "txn_live_qty");

        await service.TryNotifyFulfillmentFailedAsync(snapshot, "Quantity 60 exceeds automatic fulfillment safety cap (50).");
        await service.TryNotifyFulfillmentFailedAsync(snapshot, "Quantity 60 exceeds automatic fulfillment safety cap (50).");

        Assert.AreEqual(2, client.CreatedRequests.Count);
        var first = client.CreatedRequests[0];
        var second = client.CreatedRequests[1];
        Assert.AreEqual(SupportTicket.Sev2, first.Level);
        Assert.AreEqual(first.ReportId, second.ReportId);
        Assert.AreEqual("https://licenses.anduinos.com/CommerceAdmin/Index?searchQuery=txn_live_qty", first.InvestigateUrl);
        Assert.Contains("txn_live_qty", first.Title);
        Assert.Contains("buyer@example.com", first.Content ?? string.Empty);
    }

    [TestMethod]
    public async Task LiveFulfillmentFailed_OutOfStock_EscalatesToSev1()
    {
        var client = new CapturingAlertCenterClient();
        var service = new CommerceAlertService(client, new StubAlertCenterSettingsProvider(), NullLogger<CommerceAlertService>.Instance);
        var snapshot = CreateSnapshot(CommerceEnvironment.Live, orderId: 102, txId: "txn_live_oos");

        await service.TryNotifyFulfillmentFailedAsync(snapshot, "No available activation codes left in stock.");

        Assert.AreEqual(1, client.CreatedRequests.Count);
        Assert.AreEqual(SupportTicket.Sev1, client.CreatedRequests[0].Level);
    }

    [TestMethod]
    public async Task LiveEmailDeliveryFailed_CreatesSev3Alert()
    {
        var client = new CapturingAlertCenterClient();
        var service = new CommerceAlertService(client, new StubAlertCenterSettingsProvider(), NullLogger<CommerceAlertService>.Instance);
        var snapshot = CreateSnapshot(CommerceEnvironment.Live, orderId: 103, txId: "txn_live_smtp");

        await service.TryNotifyEmailDeliveryFailedAsync(snapshot, "SMTP delivery failed: Connection timed out");

        Assert.AreEqual(1, client.CreatedRequests.Count);
        Assert.AreEqual(SupportTicket.Sev3, client.CreatedRequests[0].Level);
        Assert.AreEqual(
            CommerceAlertService.ComputeDeterministicReportId(103, CommerceAlertService.EmailDeliveryFailedKind),
            client.CreatedRequests[0].ReportId);
        Assert.Contains("Connection timed out", client.CreatedRequests[0].Content ?? string.Empty);
    }

    [TestMethod]
    public async Task LiveChargebackApproved_CreatesSev3Alert()
    {
        var client = new CapturingAlertCenterClient();
        var service = new CommerceAlertService(client, new StubAlertCenterSettingsProvider(), NullLogger<CommerceAlertService>.Instance);
        var snapshot = CreateSnapshot(CommerceEnvironment.Live, orderId: 104, txId: "txn_live_cb");

        await service.TryNotifyChargebackApprovedAsync(snapshot, "adj_cb_99", 2900, revokedCodeCount: 1);

        Assert.AreEqual(1, client.CreatedRequests.Count);
        var req = client.CreatedRequests[0];
        Assert.AreEqual(SupportTicket.Sev3, req.Level);
        Assert.Contains("adj_cb_99", req.Content ?? string.Empty);
        Assert.Contains("Revoked License Codes: 1", req.Content ?? string.Empty);
    }

    [TestMethod]
    public async Task SandboxOrders_NeverCreateAlertCenterIncidents()
    {
        var client = new CapturingAlertCenterClient();
        var service = new CommerceAlertService(client, new StubAlertCenterSettingsProvider(), NullLogger<CommerceAlertService>.Instance);
        var snapshot = CreateSnapshot(CommerceEnvironment.Sandbox, orderId: 201, txId: "txn_sbx_001");

        await service.TryNotifyFulfillmentFailedAsync(snapshot, "No available activation codes left in stock.");
        await service.TryNotifyEmailDeliveryFailedAsync(snapshot, "SMTP error");
        await service.TryNotifyChargebackApprovedAsync(snapshot, "adj_sbx_1", 2900, 1);

        Assert.IsEmpty(client.CreatedRequests);
    }

    [TestMethod]
    public async Task AlertCenterOutage_IsSwallowedWithoutThrowing()
    {
        var client = new CapturingAlertCenterClient
        {
            CreateFailure = new InvalidOperationException("Simulated AlertCenter outage.")
        };
        var service = new CommerceAlertService(client, new StubAlertCenterSettingsProvider(), NullLogger<CommerceAlertService>.Instance);
        var snapshot = CreateSnapshot(CommerceEnvironment.Live, orderId: 301, txId: "txn_live_err");

        await service.TryNotifyFulfillmentFailedAsync(snapshot, "Database timeout");
        await service.TryNotifyEmailDeliveryFailedAsync(snapshot, "SMTP refused");
        await service.TryNotifyChargebackApprovedAsync(snapshot, "adj_1", 2900, 1);

        Assert.IsEmpty(client.CreatedRequests);
    }

    [TestMethod]
    public async Task AlertCenterNotConfigured_SkipsIncidentCreation()
    {
        var client = new CapturingAlertCenterClient(configured: false);
        var service = new CommerceAlertService(client, new StubAlertCenterSettingsProvider(), NullLogger<CommerceAlertService>.Instance);
        var snapshot = CreateSnapshot(CommerceEnvironment.Live, orderId: 302, txId: "txn_live_nocfg");

        await service.TryNotifyFulfillmentFailedAsync(snapshot, "Database timeout");

        Assert.IsEmpty(client.CreatedRequests);
    }
}
