using System.Globalization;

namespace Aiursoft.LicenseServer.Services.Commerce;

public static class CurrencyFormatter
{
    private static readonly HashSet<string> ZeroDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "BIF", "CLP", "DJF", "GNF", "JPY", "KMF", "KRW", "MGA",
        "PYG", "RWF", "UGX", "VND", "VUV", "XAF", "XOF", "XPF"
    };

    public static int GetMinorUnitDigits(string? currencyCode)
    {
        if (string.IsNullOrWhiteSpace(currencyCode))
        {
            return 2;
        }

        return ZeroDecimalCurrencies.Contains(currencyCode.Trim()) ? 0 : 2;
    }

    public static string FormatMinorAmount(long minorAmount, string? currencyCode)
    {
        var code = string.IsNullOrWhiteSpace(currencyCode)
            ? "USD"
            : currencyCode.Trim().ToUpperInvariant();
        var digits = GetMinorUnitDigits(code);
        var formattedNumber = digits == 0
            ? minorAmount.ToString("N0", CultureInfo.InvariantCulture)
            : (minorAmount / 100m).ToString("N2", CultureInfo.InvariantCulture);

        var symbol = code switch
        {
            "USD" => "$",
            "EUR" => "€",
            "GBP" => "£",
            "CNY" or "JPY" => "¥",
            "HKD" => "HK$",
            _ => string.Empty
        };

        return string.IsNullOrEmpty(symbol)
            ? $"{formattedNumber} {code}"
            : $"{symbol}{formattedNumber} {code}";
    }
}
