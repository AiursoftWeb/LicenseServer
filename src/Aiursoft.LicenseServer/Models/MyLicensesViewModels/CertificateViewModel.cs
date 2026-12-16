using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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

    public required string BarcodeSvg { get; init; }

    public required string StickerBarcodeSvg { get; init; }

    public required string VerificationQrSvg { get; init; }

    public required string StickerQrSvg { get; init; }

    public static CertificateViewModel FromLicense(
        LicenseCode license,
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

        var certNumber = string.Create(CultureInfo.InvariantCulture, $"AOS2-{license.Id:D6}");
        var digestSource = $"AnduinOS-COA-v1:{license.Id}:{license.Code}";
        var digestHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestSource)))[..12];

        const string verifyUrl = "https://licenses.anduinos.com/MyLicenses";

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
            BarcodeSvg = CertificateGraphicsService.GenerateCode128BSvg(formattedCode, barHeight: 46, quietZoneModules: 10, cssClass: "coa-barcode-svg"),
            StickerBarcodeSvg = CertificateGraphicsService.GenerateCode128BSvg(formattedCode, barHeight: 22, quietZoneModules: 6, cssClass: "coa-sticker-barcode-svg"),
            VerificationQrSvg = CertificateGraphicsService.GenerateQrCodeSvg(verifyUrl, quietZone: 2, cssClass: "coa-qr-svg"),
            StickerQrSvg = CertificateGraphicsService.GenerateQrCodeSvg(verifyUrl, quietZone: 1, cssClass: "coa-sticker-qr-svg")
        };
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
