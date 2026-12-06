using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.LicenseServer.Services.Commerce;

public record PaddleSignatureVerificationResult(
    bool IsValid,
    string? ErrorReason = null,
    long? Timestamp = null);

public class PaddleSignatureVerifier : ISingletonDependency
{
    public static readonly TimeSpan DefaultReplayTolerance = TimeSpan.FromMinutes(5);
    private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    public PaddleSignatureVerificationResult Verify(
        string? signatureHeader,
        string rawBody,
        string secret,
        DateTimeOffset? nowUtc = null,
        TimeSpan? tolerance = null)
    {
        if (string.IsNullOrWhiteSpace(secret))
        {
            return new PaddleSignatureVerificationResult(false, "Webhook secret is not configured.");
        }

        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            return new PaddleSignatureVerificationResult(false, "Missing Paddle-Signature header.");
        }

        long? parsedTimestamp = null;
        var candidateHashes = new List<string>();

        var parts = signatureHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            var eqIndex = part.IndexOf('=');
            if (eqIndex <= 0 || eqIndex == part.Length - 1)
            {
                continue;
            }

            var key = part[..eqIndex].Trim();
            var value = part[(eqIndex + 1)..].Trim();
            if (string.Equals(key, "ts", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts))
                {
                    parsedTimestamp = ts;
                }
            }
            else if (string.Equals(key, "h1", StringComparison.OrdinalIgnoreCase))
            {
                candidateHashes.Add(value);
            }
        }

        if (!parsedTimestamp.HasValue)
        {
            return new PaddleSignatureVerificationResult(false, "Missing or invalid ts component in Paddle-Signature header.");
        }

        if (parsedTimestamp.Value < MinUnixSeconds || parsedTimestamp.Value > MaxUnixSeconds)
        {
            return new PaddleSignatureVerificationResult(
                false,
                "Webhook timestamp is out of valid Unix timestamp range.",
                parsedTimestamp);
        }

        if (candidateHashes.Count == 0)
        {
            return new PaddleSignatureVerificationResult(false, "Missing h1 signature component in Paddle-Signature header.");
        }

        var effectiveNow = nowUtc ?? DateTimeOffset.UtcNow;
        var effectiveTolerance = tolerance ?? DefaultReplayTolerance;
        var signedAt = DateTimeOffset.FromUnixTimeSeconds(parsedTimestamp.Value);
        var drift = (effectiveNow - signedAt).Duration();
        if (drift > effectiveTolerance)
        {
            return new PaddleSignatureVerificationResult(
                false,
                $"Webhook timestamp is outside the allowed replay window ({effectiveTolerance.TotalSeconds:0}s).",
                parsedTimestamp);
        }

        var expectedBytes = ComputeHmacSha256Bytes(parsedTimestamp.Value, rawBody, secret);
        foreach (var candidate in candidateHashes)
        {
            if (TryDecodeHex(candidate, out var candidateBytes) &&
                candidateBytes.Length == expectedBytes.Length &&
                CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes))
            {
                return new PaddleSignatureVerificationResult(true, null, parsedTimestamp);
            }
        }

        return new PaddleSignatureVerificationResult(false, "Paddle-Signature HMAC verification failed.", parsedTimestamp);
    }

    public static string ComputeSignatureHeader(string rawBody, string secret, long unixTimestamp)
    {
        var hashBytes = ComputeHmacSha256Bytes(unixTimestamp, rawBody, secret);
        var hex = Convert.ToHexStringLower(hashBytes);
        return $"ts={unixTimestamp};h1={hex}";
    }

    private static byte[] ComputeHmacSha256Bytes(long unixTimestamp, string rawBody, string secret)
    {
        var signedPayload = $"{unixTimestamp.ToString(CultureInfo.InvariantCulture)}:{rawBody}";
        var keyBytes = Encoding.UTF8.GetBytes(secret);
        var payloadBytes = Encoding.UTF8.GetBytes(signedPayload);
        return HMACSHA256.HashData(keyBytes, payloadBytes);
    }

    private static bool TryDecodeHex(string hex, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(hex) || hex.Length % 2 != 0)
        {
            return false;
        }

        try
        {
            bytes = Convert.FromHexString(hex);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
