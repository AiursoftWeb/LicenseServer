using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;

namespace Aiursoft.LicenseServer.Models.MyLicensesViewModels;

public sealed class CertificateViewModel
{
    public required int LicenseId { get; init; }

    public required string CertificateNumber { get; init; }

    public required string ProductEditionName { get; init; }

    public required string FormattedCode { get; init; }

    public required string MaskedCode { get; init; }

    public required string VerificationDigest { get; init; }

    public required DateTime IssuedAtUtc { get; init; }

    public DateTime? SupportExpiresAtUtc { get; init; }

    public required int MaxActiveDevices { get; init; }

    public required string ChannelLabel { get; init; }

    public string? HolderName { get; init; }

    public string? OrderReference { get; init; }

    public required bool IsSandboxOrder { get; init; }

    public required string BackUrl { get; init; }

    public required string BackLabel { get; init; }

    public required string FullBarcodeSvg { get; init; }

    public required string MaskedBarcodeSvg { get; init; }

    public required string StickerFullBarcodeSvg { get; init; }

    public required string StickerMaskedBarcodeSvg { get; init; }

    public required string VerificationQrSvg { get; init; }

    public required string StickerQrSvg { get; init; }

    public static CertificateViewModel FromLicense(
        LicenseCode license,
        string? holderName,
        string? orderReference,
        bool isSandboxOrder,
        string backUrl,
        string backLabel)
    {
        var formattedCode = LicenseCodeFormatter.FormatDisplay(license.Code);
        var maskedCode = LicenseCodeFormatter.FormatMasked(license.Code);
        var issuedUtc = EnsureUtc(license.IssuedAtUtc ?? license.BoundAtUtc ?? DateTime.UtcNow);
        DateTime? supportExpiry = license.SupportExpiresAtUtc.HasValue
            ? EnsureUtc(license.SupportExpiresAtUtc.Value)
            : null;

        var certNumber = string.Create(CultureInfo.InvariantCulture, $"AOS2-{license.Id:D6}");
        var digestSource = $"AnduinOS-COA-v1:{license.Id}:{license.Code}";
        var digestHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestSource)))[..12];

        var channelLabel = license.Channel switch
        {
            LicenseIssueChannel.Paddle => "Paddle (Merchant of Record)",
            LicenseIssueChannel.Website => "Official Store",
            LicenseIssueChannel.Gift => "Official Complimentary Grant",
            LicenseIssueChannel.Internal => "Internal Issuance",
            LicenseIssueChannel.Taobao => "Authorized Partner (Taobao)",
            LicenseIssueChannel.Amazon => "Authorized Partner (Amazon)",
            _ => "AIURSOFT Direct"
        };

        var redactedBarcodePayload = $"AOS2-PRO-{license.Id:D6}";
        const string verifyUrl = "https://licenses.anduinos.com/MyLicenses";

        return new CertificateViewModel
        {
            LicenseId = license.Id,
            CertificateNumber = certNumber,
            ProductEditionName = DevicePresentationHelper.GetEditionDisplayName(license.ProductEdition),
            FormattedCode = formattedCode,
            MaskedCode = maskedCode,
            VerificationDigest = digestHex,
            IssuedAtUtc = issuedUtc,
            SupportExpiresAtUtc = supportExpiry,
            MaxActiveDevices = license.MaxActiveDevices,
            ChannelLabel = channelLabel,
            HolderName = string.IsNullOrWhiteSpace(holderName) ? null : holderName.Trim(),
            OrderReference = string.IsNullOrWhiteSpace(orderReference) ? null : orderReference.Trim(),
            IsSandboxOrder = isSandboxOrder,
            BackUrl = backUrl,
            BackLabel = backLabel,
            FullBarcodeSvg = CertificateGraphicsService.GenerateCode128BSvg(formattedCode, barHeight: 46, quietZoneModules: 10, cssClass: "coa-barcode-svg"),
            MaskedBarcodeSvg = CertificateGraphicsService.GenerateCode128BSvg(redactedBarcodePayload, barHeight: 46, quietZoneModules: 10, cssClass: "coa-barcode-svg"),
            StickerFullBarcodeSvg = CertificateGraphicsService.GenerateCode128BSvg(formattedCode, barHeight: 22, quietZoneModules: 6, cssClass: "coa-sticker-barcode-svg"),
            StickerMaskedBarcodeSvg = CertificateGraphicsService.GenerateCode128BSvg(redactedBarcodePayload, barHeight: 22, quietZoneModules: 6, cssClass: "coa-sticker-barcode-svg"),
            VerificationQrSvg = CertificateGraphicsService.GenerateQrCodeSvg(verifyUrl, quietZone: 2, cssClass: "coa-qr-svg"),
            StickerQrSvg = CertificateGraphicsService.GenerateQrCodeSvg(verifyUrl, quietZone: 1, cssClass: "coa-sticker-qr-svg")
        };
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
