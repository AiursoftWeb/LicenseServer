using System.Globalization;

namespace Aiursoft.LicenseServer.Services.Commerce;

/// <summary>
/// Maps ASP.NET Core UI cultures to Paddle Billing v2 Checkout locale codes.
/// Returns <c>null</c> for cultures without a direct Paddle locale so Paddle.js
/// falls back cleanly to browser/location auto-detection.
/// </summary>
public static class PaddleLocaleMapper
{
    private static readonly HashSet<string> SupportedTwoLetterLocales = new(StringComparer.OrdinalIgnoreCase)
    {
        "ar",
        "da",
        "de",
        "en",
        "es",
        "fr",
        "it",
        "ja",
        "ko",
        "nl",
        "no",
        "pl",
        "pt",
        "ru",
        "sv",
        "tr"
    };

    public static string? Resolve(CultureInfo? culture)
    {
        return Resolve(culture?.Name);
    }

    public static string? Resolve(string? cultureName)
    {
        if (string.IsNullOrWhiteSpace(cultureName))
        {
            return null;
        }

        var normalized = cultureName.Trim().Replace('_', '-');
        if (normalized.Length == 0)
        {
            return null;
        }

        var segments = normalized.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        var lang = segments[0].ToLowerInvariant();

        if (lang == "zh")
        {
            var isTraditional = segments.Skip(1).Any(s =>
                s.Equals("hant", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("tw", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("hk", StringComparison.OrdinalIgnoreCase) ||
                s.Equals("mo", StringComparison.OrdinalIgnoreCase));
            return isTraditional ? "zh-TW" : "zh-Hans";
        }

        if (lang == "pt")
        {
            var isBrazil = segments.Skip(1).Any(s => s.Equals("br", StringComparison.OrdinalIgnoreCase));
            return isBrazil ? "pt-BR" : "pt";
        }

        if (lang is "nb" or "nn" or "no")
        {
            return "no";
        }

        return SupportedTwoLetterLocales.Contains(lang) ? lang : null;
    }
}
