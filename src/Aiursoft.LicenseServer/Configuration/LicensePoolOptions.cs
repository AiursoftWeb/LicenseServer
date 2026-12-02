namespace Aiursoft.LicenseServer.Configuration;

public class LicensePoolOptions
{
    public const string SectionName = "LicensePool";

    public int PoolSize { get; set; } = 1 << 21; // 2,097,152 (max 21 binary-search steps)

    public string ProductEdition { get; set; } = "anduinos-pro-2";

    public string HashPrefix { get; set; } = "AnduinOS-Pro-2:";

    public string SigningKeyId { get; set; } = "pro-2026-v1";

    public int DefaultMaxActiveDevices { get; set; } = 7;

    public int DefaultMaxLifetimeDevices { get; set; } = 45;

    public bool AutoInitializeOnStartup { get; set; } = true;
}
