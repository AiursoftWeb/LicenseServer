using Aiursoft.AiurProtocol.Services;
using Aiursoft.AlertCenter.SDK;
using Aiursoft.AlertCenter.SDK.Models;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.Scanner.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.LicenseServer.Services.Support;

public interface ISupportAlertCenterClient
{
    Task<bool> IsConfiguredAsync();
    Task<string?> BuildTicketInvestigateUrlAsync(int ticketId);
    Task<string?> BuildCommerceSearchUrlAsync(string searchQuery);
    Task<string?> BuildIncidentUrlAsync(Guid incidentId);
    Task<CreateIncidentResponse> CreateIncidentAsync(CreateIncidentRequest request);
    Task<GetIncidentResponse> GetIncidentAsync(Guid incidentId);
    Task<CreateIncidentCommentResponse> CreateCommentAsync(Guid incidentId, CreateIncidentCommentRequest request);
    Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid incidentId, ChangeIncidentSeverityRequest request);
    Task<MitigateIncidentResponse> MitigateAsync(Guid incidentId, MitigateIncidentRequest request);
    Task<ResolveIncidentResponse> ResolveAsync(Guid incidentId, ResolveIncidentRequest request);
    Task<ReopenIncidentResponse> ReopenAsync(Guid incidentId, ReopenIncidentRequest request);
}

public sealed class SupportAlertCenterClient(
    AiurProtocolClient http,
    IAlertCenterSettingsProvider settingsProvider,
    ILogger<AlertCenterApiClient> logger) : ISupportAlertCenterClient, IScopedDependency
{
    private async Task<AlertCenterApiClient> CreateClientAsync()
    {
        var settings = await settingsProvider.GetAsync();
        settings.Validate();
        return new AlertCenterApiClient(
            http,
            Options.Create(new AlertCenterApiOptions
            {
                Endpoint = settings.Endpoint.TrimEnd('/'),
                ApiKey = settings.ApiKey
            }),
            new SnapshotKeyProvider(settings.ApiKey),
            logger);
    }

    public async Task<bool> IsConfiguredAsync()
    {
        var settings = await settingsProvider.GetAsync();
        return settings.IsConfigured;
    }

    public async Task<string?> BuildTicketInvestigateUrlAsync(int ticketId)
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

        return $"{trimmed}/SupportAdmin/Details/{ticketId}";
    }

    public async Task<string?> BuildCommerceSearchUrlAsync(string searchQuery)
    {
        if (string.IsNullOrWhiteSpace(searchQuery))
        {
            return null;
        }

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

        return $"{trimmed}/CommerceAdmin/Index?searchQuery={Uri.EscapeDataString(searchQuery.Trim())}";
    }

    public async Task<string?> BuildIncidentUrlAsync(Guid incidentId)
    {
        var settings = await settingsProvider.GetAsync();
        if (string.IsNullOrWhiteSpace(settings.Endpoint))
        {
            return null;
        }

        var trimmed = settings.Endpoint.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return $"{trimmed}/Incidents/Details/{incidentId}";
    }

    public async Task<CreateIncidentResponse> CreateIncidentAsync(CreateIncidentRequest request) =>
        await (await CreateClientAsync()).CreateIncidentAsync(request);

    public async Task<GetIncidentResponse> GetIncidentAsync(Guid incidentId) =>
        await (await CreateClientAsync()).GetIncidentAsync(incidentId);

    public async Task<CreateIncidentCommentResponse> CreateCommentAsync(Guid incidentId, CreateIncidentCommentRequest request) =>
        await (await CreateClientAsync()).CreateIncidentCommentAsync(incidentId, request);

    public async Task<ChangeIncidentSeverityResponse> ChangeSeverityAsync(Guid incidentId, ChangeIncidentSeverityRequest request) =>
        await (await CreateClientAsync()).ChangeIncidentSeverityAsync(incidentId, request);

    public async Task<MitigateIncidentResponse> MitigateAsync(Guid incidentId, MitigateIncidentRequest request) =>
        await (await CreateClientAsync()).MitigateIncidentAsync(incidentId, request);

    public async Task<ResolveIncidentResponse> ResolveAsync(Guid incidentId, ResolveIncidentRequest request) =>
        await (await CreateClientAsync()).ResolveIncidentAsync(incidentId, request);

    public async Task<ReopenIncidentResponse> ReopenAsync(Guid incidentId, ReopenIncidentRequest request) =>
        await (await CreateClientAsync()).ReopenIncidentAsync(incidentId, request);

    private sealed class SnapshotKeyProvider(string key) : IAlertCenterApiKeyProvider
    {
        public ValueTask<string> GetApiKeyAsync() => ValueTask.FromResult(key);
    }
}
