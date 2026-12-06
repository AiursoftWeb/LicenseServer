using System.Text;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Services.Commerce;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.LicenseServer.Controllers;

[AllowAnonymous]
[IgnoreAntiforgeryToken]
[ApiController]
[Route("api/webhooks/paddle")]
public class PaddleWebhookController(
    IPaddleSettingsProvider settingsProvider,
    PaddleSignatureVerifier signatureVerifier,
    PaddleWebhookService webhookService,
    ILogger<PaddleWebhookController> logger) : ControllerBase
{
    private const long MaxWebhookPayloadBytes = 1_048_576; // 1 MiB

    [HttpPost]
    [RequestSizeLimit(MaxWebhookPayloadBytes)]
    public async Task<IActionResult> Receive(CancellationToken cancellationToken)
    {
        var settings = await settingsProvider.GetAsync();
        if (!settings.IsWebhookConfigured)
        {
            logger.LogWarning("Rejected Paddle webhook request because Paddle integration or webhook secret is not configured.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "Paddle webhook receiver is not configured."
            });
        }

        string rawBody;
        using (var reader = new StreamReader(Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true))
        {
            rawBody = await reader.ReadToEndAsync(cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(rawBody))
        {
            return BadRequest(new { error = "Empty webhook payload." });
        }

        var signatureHeader = Request.Headers["Paddle-Signature"].ToString();
        var verification = signatureVerifier.Verify(signatureHeader, rawBody, settings.WebhookSecret);
        if (!verification.IsValid)
        {
            logger.LogWarning(
                "Rejected Paddle webhook with invalid signature ({Reason}) in {Environment}.",
                verification.ErrorReason,
                settings.EnvironmentName);
            return Unauthorized(new
            {
                error = "Invalid Paddle-Signature."
            });
        }

        var remoteIp = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        // Once signature is verified, decouple fulfillment & DB persistence from HTTP RequestAborted
        // so a client timeout never leaves an order half-committed or skips status persistence.
        var result = await webhookService.ProcessWebhookAsync(rawBody, settings, remoteIp, CancellationToken.None);
        if (!result.Accepted)
        {
            return BadRequest(new
            {
                error = result.Message
            });
        }

        return Ok(new
        {
            received = true,
            duplicate = result.Duplicate,
            event_id = result.EventId,
            event_type = result.EventType,
            status = result.Status.ToString(),
            order_id = result.OrderId
        });
    }
}
