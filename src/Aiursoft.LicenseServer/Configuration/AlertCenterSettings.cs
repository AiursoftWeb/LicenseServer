using System.Globalization;
using Aiursoft.LicenseServer.Services;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.LicenseServer.Configuration;

public sealed record AlertCenterSettings(
    bool Enabled,
    string Endpoint,
    string ApiKey,
    string PublicBaseUrl,
    double EscalationHours)
{
    public bool IsConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(Endpoint) &&
        !string.IsNullOrWhiteSpace(ApiKey) &&
        Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    public TimeSpan EscalationThreshold =>
        TimeSpan.FromHours(EscalationHours > 0 ? EscalationHours : 8d);

    public void Validate()
    {
        if (!Enabled)
        {
            throw new InvalidOperationException("AlertCenter integration is disabled.");
        }

        if (string.IsNullOrWhiteSpace(Endpoint) ||
            !Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("AlertCenter Endpoint must be a valid HTTP or HTTPS URL.");
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("AlertCenter API key is not configured.");
        }
    }
}

public interface IAlertCenterSettingsProvider
{
    Task<AlertCenterSettings> GetAsync();
}

public sealed class AlertCenterSettingsProvider(GlobalSettingsService globalSettings)
    : IAlertCenterSettingsProvider, IScopedDependency
{
    public async Task<AlertCenterSettings> GetAsync()
    {
        var enabled = await globalSettings.GetBoolSettingAsync(SettingsMap.AlertCenterEnabled);
        var endpoint = (await globalSettings.GetSettingValueAsync(SettingsMap.AlertCenterEndpoint)).Trim();
        var apiKey = (await globalSettings.GetSettingValueAsync(SettingsMap.AlertCenterApiKey)).Trim();
        var publicBaseUrl = (await globalSettings.GetSettingValueAsync(SettingsMap.AlertCenterPublicBaseUrl)).Trim();
        var rawHours = (await globalSettings.GetSettingValueAsync(SettingsMap.SupportEscalationHours)).Trim();

        var escalationHours = double.TryParse(rawHours, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
                              double.IsFinite(parsed) &&
                              parsed > 0
            ? parsed
            : 8d;

        return new AlertCenterSettings(
            Enabled: enabled,
            Endpoint: endpoint,
            ApiKey: apiKey,
            PublicBaseUrl: publicBaseUrl,
            EscalationHours: escalationHours);
    }
}
