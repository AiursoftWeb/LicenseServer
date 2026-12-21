using System.Globalization;
using Aiursoft.LicenseServer.Services.Commerce;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public class PaddleLocaleMapperTests
{
    [TestMethod]
    [DataRow("zh-CN", "zh-Hans")]
    [DataRow("zh-SG", "zh-Hans")]
    [DataRow("zh-Hans", "zh-Hans")]
    [DataRow("zh-Hans-CN", "zh-Hans")]
    [DataRow("zh", "zh-Hans")]
    [DataRow("zh-TW", "zh-TW")]
    [DataRow("zh-HK", "zh-TW")]
    [DataRow("zh-MO", "zh-TW")]
    [DataRow("zh-Hant", "zh-TW")]
    [DataRow("zh-Hant-TW", "zh-TW")]
    [DataRow("zh_CN", "zh-Hans")]
    [DataRow("en-US", "en")]
    [DataRow("en-GB", "en")]
    [DataRow("ja-JP", "ja")]
    [DataRow("ko-KR", "ko")]
    [DataRow("de-DE", "de")]
    [DataRow("fr-FR", "fr")]
    [DataRow("es-ES", "es")]
    [DataRow("es-MX", "es")]
    [DataRow("it-IT", "it")]
    [DataRow("nl-NL", "nl")]
    [DataRow("pl-PL", "pl")]
    [DataRow("ru-RU", "ru")]
    [DataRow("sv-SE", "sv")]
    [DataRow("da-DK", "da")]
    [DataRow("tr-TR", "tr")]
    [DataRow("ar-SA", "ar")]
    [DataRow("pt-BR", "pt-BR")]
    [DataRow("pt-PT", "pt")]
    [DataRow("pt", "pt")]
    [DataRow("nb-NO", "no")]
    [DataRow("nn-NO", "no")]
    [DataRow("no", "no")]
    public void Resolve_MapsSupportedCulturesToPaddleBillingV2Locales(string cultureName, string expected)
    {
        Assert.AreEqual(expected, PaddleLocaleMapper.Resolve(cultureName));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    [DataRow("vi-VN")]
    [DataRow("th-TH")]
    [DataRow("uk-UA")]
    [DataRow("id-ID")]
    public void Resolve_ReturnsNullForUnsupportedOrEmptyCultures(string? cultureName)
    {
        Assert.IsNull(PaddleLocaleMapper.Resolve(cultureName));
    }

    [TestMethod]
    public void Resolve_AcceptsCultureInfoOverload()
    {
        Assert.AreEqual("zh-Hans", PaddleLocaleMapper.Resolve(CultureInfo.GetCultureInfo("zh-CN")));
        Assert.AreEqual("zh-TW", PaddleLocaleMapper.Resolve(CultureInfo.GetCultureInfo("zh-TW")));
        Assert.AreEqual("en", PaddleLocaleMapper.Resolve(CultureInfo.GetCultureInfo("en-US")));
        Assert.IsNull(PaddleLocaleMapper.Resolve(CultureInfo.InvariantCulture));
    }
}
