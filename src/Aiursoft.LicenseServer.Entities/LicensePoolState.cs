using System.ComponentModel.DataAnnotations;

namespace Aiursoft.LicenseServer.Entities;

public class LicensePoolState
{
    [Key]
    public int Id { get; set; } = 1;

    public bool Initiated { get; set; }

    [MaxLength(64)]
    public string ProductEdition { get; set; } = "anduinos-pro-2";

    [MaxLength(64)]
    public string HashPrefix { get; set; } = "AnduinOS-Pro-2:";

    public int TotalCodes { get; set; }

    [MaxLength(64)]
    public string SigningKeyId { get; set; } = "pro-2026-v1";

    [MaxLength(256)]
    public string SigningPublicKeyBase64 { get; set; } = string.Empty;

    [MaxLength(1024)]
    public string SigningPrivateKeyProtected { get; set; } = string.Empty;

    [MaxLength(64)]
    public string ArchiveSha256 { get; set; } = string.Empty;

    [MaxLength(256)]
    public string ArchiveSignatureBase64 { get; set; } = string.Empty;

    public DateTime? InitiatedAtUtc { get; set; }
}
