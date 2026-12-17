using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;

namespace Aiursoft.LicenseServer.Models.MyLicensesViewModels;

public sealed class CertificateViewModel
{
    public required string CertificateNumber { get; init; }

    public required string ProductEditionName { get; init; }

    public required string FormattedCode { get; init; }

    public required string VerificationDigest { get; init; }

    public required DateTime IssuedAtUtc { get; init; }

    public DateTime? SupportExpiresAtUtc { get; init; }

    public required int MaxActiveDevices { get; init; }

    public string? HolderName { get; init; }

    public required bool IsSandboxOrder { get; init; }

    public required string BackUrl { get; init; }

    public required string BackLabel { get; init; }

    public required string DownloadUrl { get; init; }

    public required string VerificationUrl { get; init; }

    public required string BarcodeSvg { get; init; }

    public required string StickerBarcodeSvg { get; init; }

    public required string DownloadQrSvg { get; init; }

    public required string VerificationQrSvg { get; init; }

    public required string StickerQrSvg { get; init; }

    /// <summary>
    /// Stateless, strictly monotonic, collision-free order-preserving sequence mapping.
    /// Partitions N+ into disjoint buckets [floor(S*(n-1))+1, floor(S*n)] and selects a
    /// deterministic SHA-256 jittered point inside bucket n, then adds the configured offset.
    /// </summary>
    public static long ComputeDisplayCertificateSequence(
        int licenseId,
        decimal scale,
        long offset,
        string? salt)
    {
        var n = Math.Max(1, licenseId);
        var safeScale = Math.Clamp(scale, 1.0m, 100.0m);
        var safeOffset = Math.Clamp(offset, 0L, 10_000_000L);

        var lower = (long)decimal.Floor(safeScale * (n - 1)) + 1;
        var upper = (long)decimal.Floor(safeScale * n);
        var width = Math.Max(1L, upper - lower + 1);

        long jitter = 0;
        if (width > 1)
        {
            var payload = string.Create(
                CultureInfo.InvariantCulture,
                $"{salt ?? string.Empty}:AnduinOS-COA-Seq:{n}");
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
            var hashVal = BinaryPrimitives.ReadUInt64LittleEndian(hash);
            jitter = (long)(hashVal % (ulong)width);
        }

        return safeOffset + lower + jitter;
    }

    public static CertificateViewModel FromLicense(
        LicenseCode license,
        LicensePoolOptions poolOptions,
        string? holderName,
        bool isSandboxOrder,
        string backUrl,
        string backLabel)
    {
        var formattedCode = LicenseCodeFormatter.FormatDisplay(license.Code);
        var issuedUtc = EnsureUtc(license.IssuedAtUtc ?? license.BoundAtUtc ?? DateTime.UtcNow);
        DateTime? supportExpiry = license.SupportExpiresAtUtc.HasValue
            ? EnsureUtc(license.SupportExpiresAtUtc.Value)
            : null;

        var displaySeq = ComputeDisplayCertificateSequence(
            license.Id,
            poolOptions.CertificateNumberScale,
            poolOptions.CertificateNumberOffset,
            poolOptions.CertificateNumberSalt);
        var certNumber = string.Create(CultureInfo.InvariantCulture, $"AOS2-{displaySeq:D6}");
        var digestSource = $"AnduinOS-COA-v1:{license.Id}:{license.Code}";
        var digestHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestSource)))[..12];

        const string downloadUrl = "https://www.anduinos.com/#download-links";
        const string verifyUrl = "https://licenses.anduinos.com/MyLicenses?redeem=true";

        return new CertificateViewModel
        {
            CertificateNumber = certNumber,
            ProductEditionName = DevicePresentationHelper.GetEditionDisplayName(license.ProductEdition),
            FormattedCode = formattedCode,
            VerificationDigest = digestHex,
            IssuedAtUtc = issuedUtc,
            SupportExpiresAtUtc = supportExpiry,
            MaxActiveDevices = license.MaxActiveDevices,
            HolderName = string.IsNullOrWhiteSpace(holderName) ? null : holderName.Trim(),
            IsSandboxOrder = isSandboxOrder,
            BackUrl = backUrl,
            BackLabel = backLabel,
            DownloadUrl = downloadUrl,
            VerificationUrl = verifyUrl,
            BarcodeSvg = CertificateGraphicsService.GenerateCode128BSvg(formattedCode, barHeight: 46, quietZoneModules: 10, cssClass: "coa-barcode-svg"),
            StickerBarcodeSvg = CertificateGraphicsService.GenerateCode128BSvg(formattedCode, barHeight: 22, quietZoneModules: 6, cssClass: "coa-sticker-barcode-svg"),
            DownloadQrSvg = CertificateGraphicsService.GenerateQrCodeSvg(downloadUrl, quietZone: 2, cssClass: "coa-qr-svg"),
            VerificationQrSvg = CertificateGraphicsService.GenerateQrCodeSvg(verifyUrl, quietZone: 2, cssClass: "coa-qr-svg"),
            StickerQrSvg = CertificateGraphicsService.GenerateQrCodeSvg(verifyUrl, quietZone: 1, cssClass: "coa-sticker-qr-svg")
        };
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
