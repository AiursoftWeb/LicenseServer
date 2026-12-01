using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.LicenseServer.Controllers;

[AllowAnonymous]
[LimitPerMin]
[Route("archive")]
public class ArchiveController(LicensePoolService poolService) : ControllerBase
{
    [HttpGet("licenses.bin")]
    public async Task<IActionResult> LicensesBin(CancellationToken cancellationToken)
    {
        var state = await poolService.GetPoolStateAsync(cancellationToken);
        if (state is not { Initiated: true })
        {
            Response.Headers.RetryAfter = "10";
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "License pool is still initializing. Please retry shortly." });
        }

        var path = poolService.GetLicensesBinPath();
        if (!System.IO.File.Exists(path))
        {
            await poolService.EnsurePoolInitializedAsync(cancellationToken);
        }

        if (!System.IO.File.Exists(path))
        {
            return NotFound();
        }

        var etag = $"\"{state.ArchiveSha256}\"";
        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "public, max-age=86400";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (Request.Headers.IfNoneMatch.Any(v => v?.Trim() == etag))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        return PhysicalFile(path, "application/octet-stream", "licenses.bin", enableRangeProcessing: true);
    }

    [HttpGet("licenses.bin.sig")]
    public async Task<IActionResult> LicensesBinSig(CancellationToken cancellationToken)
    {
        var state = await poolService.GetPoolStateAsync(cancellationToken);
        if (state is not { Initiated: true })
        {
            Response.Headers.RetryAfter = "10";
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "License pool is still initializing. Please retry shortly." });
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return Ok(new
        {
            key_id = state.SigningKeyId,
            product_edition = state.ProductEdition,
            total_codes = state.TotalCodes,
            sha256 = state.ArchiveSha256,
            signature = state.ArchiveSignatureBase64
        });
    }

    [HttpGet("pro-public.key")]
    public async Task<IActionResult> ProPublicKey(CancellationToken cancellationToken)
    {
        var state = await poolService.GetPoolStateAsync(cancellationToken);
        if (state is not { Initiated: true })
        {
            Response.Headers.RetryAfter = "10";
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "License pool is still initializing. Please retry shortly." });
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return Ok(new
        {
            algorithm = "Ed25519",
            key_id = state.SigningKeyId,
            product_edition = state.ProductEdition,
            public_key_base64 = state.SigningPublicKeyBase64,
            public_key_hex = Convert.ToHexStringLower(Convert.FromBase64String(state.SigningPublicKeyBase64))
        });
    }
}
