using System.Globalization;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;

namespace Aiursoft.LicenseServer.Controllers;

public class PrecheckLicenseRequest
{
    [JsonProperty("code")]
    public string? Code { get; set; }

    [JsonProperty("hw_fingerprint_hash")]
    public string? HwFingerprintHash { get; set; }
}

public class ActivateLicenseRequest
{
    [JsonProperty("code")]
    public string? Code { get; set; }

    [JsonProperty("hw_fingerprint_hash")]
    public string? HwFingerprintHash { get; set; }

    [JsonProperty("board_model_hash")]
    public string? BoardModelHash { get; set; }

    [JsonProperty("motherboard_model")]
    public string? MotherboardModel { get; set; }

    [JsonProperty("hostname")]
    public string? Hostname { get; set; }
}

public class VerifySignedLicenseRequest
{
    [JsonProperty("payload")]
    public string? Payload { get; set; }

    [JsonProperty("signature")]
    public string? Signature { get; set; }
}

[AllowAnonymous]
[IgnoreAntiforgeryToken]
[LimitPerMin]
[ApiController]
[Route("api/pro")]
public class ProLicenseApiController(LicenseManagementService licenseService) : ControllerBase
{
    private static string? FormatUtcIso(DateTime? value) =>
        value.HasValue
            ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture)
            : null;

    [HttpPost("precheck")]
    public async Task<IActionResult> Precheck([FromBody] PrecheckLicenseRequest request, CancellationToken cancellationToken)
    {
        var result = await licenseService.PrecheckAsync(request.Code, request.HwFingerprintHash, cancellationToken);
        if (result.ErrorCode == LicenseErrorCodes.PoolNotInitiated)
        {
            Response.Headers.RetryAfter = "10";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                valid = false,
                eligible = false,
                error_code = result.ErrorCode,
                message = result.Message
            });
        }

        return Ok(new
        {
            valid = result.Valid,
            eligible = result.Eligible,
            error_code = result.ErrorCode,
            message = result.Message,
            active_devices = result.ActiveDevices,
            max_active_devices = result.MaxActiveDevices,
            already_activated = result.AlreadyActivated,
            license_id = result.LicenseId,
            license_code_suffix = result.LicenseCodeSuffix,
            is_preview = result.IsPreview,
            expires_at = FormatUtcIso(result.ExpiresAtUtc)
        });
    }

    [HttpPost("activate")]
    public async Task<IActionResult> Activate([FromBody] ActivateLicenseRequest request, CancellationToken cancellationToken)
    {
        var ipAddress = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await licenseService.ActivateAsync(
            request.Code,
            request.HwFingerprintHash,
            request.BoardModelHash,
            request.MotherboardModel,
            request.Hostname,
            ipAddress,
            cancellationToken);

        if (result.ErrorCode == LicenseErrorCodes.PoolNotInitiated)
        {
            Response.Headers.RetryAfter = "10";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                success = false,
                error_code = result.ErrorCode,
                message = result.Message
            });
        }

        if (!result.Success)
        {
            var statusCode = result.ErrorCode switch
            {
                LicenseErrorCodes.InvalidCode or LicenseErrorCodes.InvalidRequest => StatusCodes.Status400BadRequest,
                LicenseErrorCodes.NotIssued or LicenseErrorCodes.Revoked or LicenseErrorCodes.Refunded
                    or LicenseErrorCodes.PreviewEnded or LicenseErrorCodes.PreviewAlreadyUsed => StatusCodes.Status403Forbidden,
                LicenseErrorCodes.ActiveLimitReached or LicenseErrorCodes.LifetimeLimitReached => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status400BadRequest
            };

            return StatusCode(statusCode, new
            {
                success = false,
                error_code = result.ErrorCode,
                message = result.Message,
                active_devices = result.ActiveDevices,
                max_active_devices = result.MaxActiveDevices,
                license_id = result.LicenseId,
                license_code_suffix = result.LicenseCodeSuffix,
                is_preview = result.IsPreview,
                expires_at = FormatUtcIso(result.ExpiresAtUtc)
            });
        }

        return Ok(new
        {
            success = true,
            message = result.Message,
            active_devices = result.ActiveDevices,
            max_active_devices = result.MaxActiveDevices,
            license_id = result.LicenseId,
            license_code_suffix = result.LicenseCodeSuffix,
            is_preview = result.IsPreview,
            expires_at = FormatUtcIso(result.ExpiresAtUtc),
            license_signed = result.Envelope
        });
    }

    [HttpPost("verify")]
    public async Task<IActionResult> Verify([FromBody] VerifySignedLicenseRequest request, CancellationToken cancellationToken)
    {
        var result = await licenseService.VerifyEnvelopeAsync(request.Payload, request.Signature, cancellationToken);
        return Ok(new
        {
            valid = result.Valid,
            message = result.Message,
            payload = result.Payload,
            current_status = result.CurrentStatus?.ToString(),
            active_devices = result.ActiveDevices,
            max_active_devices = result.MaxActiveDevices
        });
    }
}
