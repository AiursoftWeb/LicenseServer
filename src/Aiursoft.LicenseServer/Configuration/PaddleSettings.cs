using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.LicenseServer.Configuration;

public sealed record PaddleSettings(
    bool Enabled,
    CommerceEnvironment Environment,
    string ClientToken,
    string ApiKey,
    string WebhookSecret,
    string ProPriceId)
{
    public bool IsSandbox => Environment == CommerceEnvironment.Sandbox;

    public string EnvironmentName => IsSandbox ? "Sandbox" : "Live";

    public string ChannelAccountName => IsSandbox ? "paddle_hk_sandbox" : "paddle_hk_live";

    public string ApiBaseUrl => IsSandbox
        ? "https://sandbox-api.paddle.com"
        : "https://api.paddle.com";

    public bool IsCheckoutConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(ClientToken) &&
        !string.IsNullOrWhiteSpace(ProPriceId);

    public bool IsWebhookConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(WebhookSecret);

    public bool IsApiConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(ApiKey);
}

public interface IPaddleSettingsProvider
{
    Task<PaddleSettings> GetAsync();
}

public sealed class PaddleSettingsProvider(GlobalSettingsService globalSettings)
    : IPaddleSettingsProvider, IScopedDependency
{
    public async Task<PaddleSettings> GetAsync()
    {
        var enabled = await globalSettings.GetBoolSettingAsync(SettingsMap.PaddleEnabled);
        var rawEnv = (await globalSettings.GetSettingValueAsync(SettingsMap.PaddleEnvironment)).Trim();
        var env = string.Equals(rawEnv, "Live", StringComparison.OrdinalIgnoreCase)
            ? CommerceEnvironment.Live
            : CommerceEnvironment.Sandbox;
        var clientToken = (await globalSettings.GetSettingValueAsync(SettingsMap.PaddleClientToken)).Trim();
        var apiKey = (await globalSettings.GetSettingValueAsync(SettingsMap.PaddleApiKey)).Trim();
        var webhookSecret = (await globalSettings.GetSettingValueAsync(SettingsMap.PaddleWebhookSecret)).Trim();
        var proPriceId = (await globalSettings.GetSettingValueAsync(SettingsMap.PaddleProPriceId)).Trim();

        return new PaddleSettings(
            Enabled: enabled,
            Environment: env,
            ClientToken: clientToken,
            ApiKey: apiKey,
            WebhookSecret: webhookSecret,
            ProPriceId: proPriceId);
    }
}
