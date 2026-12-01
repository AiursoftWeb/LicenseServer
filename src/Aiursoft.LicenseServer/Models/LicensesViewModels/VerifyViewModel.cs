using System.ComponentModel.DataAnnotations;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.LicensesViewModels;

public class VerifyViewModel : UiStackLayoutViewModel
{
    public VerifyViewModel()
    {
        PageTitle = "Verify Activation Code";
    }

    [Display(Name = "Activation Code")]
    [MaxLength(64)]
    public string? ActivationCode { get; set; }

    [Display(Name = "Hardware Fingerprint Hash")]
    [MaxLength(128)]
    public string? HwFingerprintHash { get; set; }

    [Display(Name = "Board Model Hash")]
    [MaxLength(128)]
    public string? BoardModelHash { get; set; }

    [Display(Name = "Motherboard Model")]
    [MaxLength(256)]
    public string? MotherboardModel { get; set; }

    [Display(Name = "Hostname")]
    [MaxLength(256)]
    public string? Hostname { get; set; }

    [Display(Name = "Signed Payload (Base64)")]
    public string? SignedPayloadBase64 { get; set; }

    [Display(Name = "Ed25519 Signature (Base64)")]
    public string? SignedSignatureBase64 { get; set; }

    public LicensePrecheckResult? PrecheckResult { get; set; }

    public LicenseActivateResult? ActivateResult { get; set; }

    public LicenseVerifyResult? VerifyResult { get; set; }
}
