using Aiursoft.LicenseServer.Services;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.LicenseServer.Configuration;

public sealed record SmtpSettings(
    bool Enabled,
    string Host,
    int Port,
    bool EnableSsl,
    string Username,
    string Password,
    string FromAddress,
    string FromDisplayName)
{
    public bool IsConfigured =>
        Enabled &&
        !string.IsNullOrWhiteSpace(Host) &&
        Port is > 0 and <= 65535 &&
        !string.IsNullOrWhiteSpace(FromAddress) &&
        (string.IsNullOrWhiteSpace(Username) || !string.IsNullOrWhiteSpace(Password));
}

public interface ISmtpSettingsProvider
{
    Task<SmtpSettings> GetAsync();
}

public sealed class SmtpSettingsProvider(GlobalSettingsService globalSettings)
    : ISmtpSettingsProvider, IScopedDependency
{
    public async Task<SmtpSettings> GetAsync()
    {
        var enabled = await globalSettings.GetBoolSettingAsync(SettingsMap.SmtpEnabled);
        var host = (await globalSettings.GetSettingValueAsync(SettingsMap.SmtpHost)).Trim();
        var port = await globalSettings.GetIntSettingAsync(SettingsMap.SmtpPort);
        if (port <= 0)
        {
            port = 587;
        }

        var enableSsl = await globalSettings.GetBoolSettingAsync(SettingsMap.SmtpEnableSsl);
        var username = (await globalSettings.GetSettingValueAsync(SettingsMap.SmtpUsername)).Trim();
        var password = await globalSettings.GetSettingValueAsync(SettingsMap.SmtpPassword);
        var fromAddress = (await globalSettings.GetSettingValueAsync(SettingsMap.SmtpFromAddress)).Trim();
        var fromDisplayName = (await globalSettings.GetSettingValueAsync(SettingsMap.SmtpFromDisplayName)).Trim();
        if (string.IsNullOrWhiteSpace(fromDisplayName))
        {
            fromDisplayName = "AnduinOS License Center";
        }

        return new SmtpSettings(
            Enabled: enabled,
            Host: host,
            Port: port,
            EnableSsl: enableSsl,
            Username: username,
            Password: password,
            FromAddress: fromAddress,
            FromDisplayName: fromDisplayName);
    }
}
