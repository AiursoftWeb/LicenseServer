using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Aiursoft.LicenseServer.Services.Licensing;

public static class LicenseCodeFormatter
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    public const int NormalizedLength = 20;

    public static string GenerateRandomCode()
    {
        Span<byte> randomBytes = stackalloc byte[NormalizedLength];
        RandomNumberGenerator.Fill(randomBytes);
        Span<char> chars = stackalloc char[NormalizedLength];
        for (var i = 0; i < NormalizedLength; i++)
        {
            chars[i] = Alphabet[randomBytes[i] & 0x1F];
        }

        return new string(chars);
    }

    public static bool TryNormalize(string? input, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        Span<char> buffer = stackalloc char[NormalizedLength];
        var index = 0;
        foreach (var raw in input)
        {
            if (raw is '-' or ' ' or '\t' or '\r' or '\n')
            {
                continue;
            }

            if (index >= NormalizedLength)
            {
                return false;
            }

            var upper = char.ToUpperInvariant(raw) switch
            {
                'I' or 'L' => '1',
                'O' => '0',
                var c => c
            };

            if (!Alphabet.Contains(upper))
            {
                return false;
            }

            buffer[index++] = upper;
        }

        if (index != NormalizedLength)
        {
            return false;
        }

        normalized = new string(buffer);
        return true;
    }

    public static string FormatDisplay(string normalized)
    {
        if (normalized.Length != NormalizedLength)
        {
            return normalized;
        }

        return $"{normalized[..5]}-{normalized[5..10]}-{normalized[10..15]}-{normalized[15..20]}";
    }

    public static string FormatMasked(string normalized)
    {
        if (normalized.Length < 4)
        {
            return "****";
        }

        return $"****-****-****-{normalized[^4..]}";
    }

    public static string GetSuffix(string normalized)
    {
        return normalized.Length >= 4 ? normalized[^4..] : normalized;
    }

    public static ulong ComputeHash64(string hashPrefix, string normalizedCode)
    {
        var inputBytes = Encoding.UTF8.GetBytes(hashPrefix + normalizedCode);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(inputBytes, digest);
        return BinaryPrimitives.ReadUInt64BigEndian(digest[24..32]);
    }
}
