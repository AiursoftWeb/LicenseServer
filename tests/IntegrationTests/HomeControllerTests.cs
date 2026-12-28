using System.Net;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class HomeControllerTests : TestBase
{
    protected override string[] ServerArguments =>
    [
        $"applicationName={typeof(Startup).Assembly.GetName().Name}"
    ];

    [TestMethod]
    public async Task GetIndex()
    {
        var url = "/";
        var response = await Http.GetAsync(url);
        response.EnsureSuccessStatusCode();
        Assert.IsTrue(
            response.Headers.Vary.Any(v => string.Equals(v, "Accept-Language", StringComparison.OrdinalIgnoreCase)),
            "Expected Vary: Accept-Language header on localized /.");

        var html = await response.Content.ReadAsStringAsync();
        var decoded = WebUtility.HtmlDecode(html);
        Assert.Contains("<title>AnduinOS License Center | AnduinOS</title>", decoded, StringComparison.Ordinal);
        Assert.DoesNotContain("Licensing Center", decoded, StringComparison.Ordinal);
        Assert.Contains("License Center", html);
        Assert.Contains("My Devices", html);
        Assert.Contains("https://www.anduinos.com/terms.html", html);
        Assert.Contains("https://www.anduinos.com/privacy.html", html);
        Assert.Contains("https://www.anduinos.com/refund.html", html);
        Assert.Contains("https://discord.gg/YGBzvmyBrR", html);
        Assert.Contains("https://x.com/anduin17", html);
        Assert.Contains("https://www.linkedin.com/company/aiursoft-limited/", html);
        Assert.Contains("https://reddit.com/r/AnduinOS/", html);
        Assert.Contains("Reddit (Community-run)", html);
        Assert.Contains("<link rel=\"canonical\" href=\"https://licenses.anduinos.com/\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:type\" content=\"website\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale\" content=\"en_US\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale:alternate\" content=\"zh_CN\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale:alternate\" content=\"ar_SA\" />", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<meta property=\"og:locale:alternate\" content=\"en_US\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:site_name\" content=\"AnduinOS License Center\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"AnduinOS License Center\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image\" content=\"https://licenses.anduinos.com/images/og-buy.png\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:alt\" content=\"AnduinOS 2 Pro desktop preview\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:card\" content=\"summary_large_image\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:title\" content=\"AnduinOS License Center\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:image:alt\" content=\"AnduinOS 2 Pro desktop preview\" />", html, StringComparison.Ordinal);
        Assert.Contains("\"@type\": \"WebSite\"", html, StringComparison.Ordinal);
        Assert.Contains("\"inLanguage\": \"en-US\"", html, StringComparison.Ordinal);

        // Consumer landing page must stay jargon-free
        Assert.DoesNotContain("Ed25519", html);
        Assert.DoesNotContain("SHA-256", html);
        Assert.DoesNotContain("Cryptographic", html);
        Assert.DoesNotContain("BouncyCastle", html);
        Assert.DoesNotContain("/archive/pro-public.key", html);
        Assert.DoesNotContain("/archive/licenses.bin", html);
        Assert.DoesNotContain("Stop Coding Boilerplate", html);
        Assert.DoesNotContain("template-docs.aiursoft.com", html);
        Assert.DoesNotContain("aosver", html, StringComparison.OrdinalIgnoreCase);

        // Verify HEAD / works for social link-unfurler pre-flight checks.
        using var headReq = new HttpRequestMessage(HttpMethod.Head, "/");
        using var headResp = await Http.SendAsync(headReq);
        Assert.AreEqual(HttpStatusCode.OK, headResp.StatusCode);

        // Verify zh-CN / renders localized title, OG/Twitter tags, og:locale, and zero Licensing Center leak.
        using var zhReq = new HttpRequestMessage(HttpMethod.Get, "/");
        zhReq.Headers.AcceptLanguage.ParseAdd("zh-CN");
        using var zhResp = await Http.SendAsync(zhReq);
        zhResp.EnsureSuccessStatusCode();
        var zhDecoded = WebUtility.HtmlDecode(await zhResp.Content.ReadAsStringAsync());
        Assert.Contains("<title>AnduinOS 许可中心 | AnduinOS</title>", zhDecoded, StringComparison.Ordinal);
        Assert.DoesNotContain("Licensing Center", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale\" content=\"zh_CN\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale:alternate\" content=\"en_US\" />", zhDecoded, StringComparison.Ordinal);
        Assert.DoesNotContain("<meta property=\"og:locale:alternate\" content=\"zh_CN\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:site_name\" content=\"AnduinOS 许可中心\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"AnduinOS 许可中心\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:title\" content=\"AnduinOS 许可中心\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:alt\" content=\"AnduinOS 2 Pro 桌面预览\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:image:alt\" content=\"AnduinOS 2 Pro 桌面预览\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("\"inLanguage\": \"zh-CN\"", zhDecoded, StringComparison.Ordinal);

        // Verify ar-SA / renders localized RTL metadata.
        using var arReq = new HttpRequestMessage(HttpMethod.Get, "/");
        arReq.Headers.AcceptLanguage.ParseAdd("ar-SA");
        using var arResp = await Http.SendAsync(arReq);
        arResp.EnsureSuccessStatusCode();
        var arDecoded = WebUtility.HtmlDecode(await arResp.Content.ReadAsStringAsync());
        Assert.Contains("<meta property=\"og:locale\" content=\"ar_SA\" />", arDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:site_name\" content=\"مركز تراخيص AnduinOS\" />", arDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"مركز تراخيص AnduinOS\" />", arDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:title\" content=\"مركز تراخيص AnduinOS\" />", arDecoded, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task GetBuyPageLegalLinksAndComplianceCopy()
    {
        var response = await Http.GetAsync("/Buy");
        response.EnsureSuccessStatusCode();
        Assert.IsTrue(
            response.Headers.Vary.Any(v => string.Equals(v, "Accept-Language", StringComparison.OrdinalIgnoreCase)),
            "Expected Vary: Accept-Language header on localized /Buy.");

        var html = await response.Content.ReadAsStringAsync();
        var decoded = WebUtility.HtmlDecode(html);
        Assert.Contains("<title>Buy AnduinOS 2 Pro | AnduinOS License Center</title>", decoded, StringComparison.Ordinal);
        Assert.DoesNotContain("Licensing Center", decoded, StringComparison.Ordinal);
        Assert.Contains("href=\"https://www.anduinos.com/terms.html\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://www.anduinos.com/privacy.html\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://www.anduinos.com/refund.html\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"https://www.anduinos.com/terms\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"https://www.anduinos.com/privacy\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"https://www.anduinos.com/refund\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("aosver", decoded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("About AnduinOS", decoded, StringComparison.Ordinal);
        Assert.Contains("AnduinOS 2.x release series", decoded, StringComparison.Ordinal);
        Assert.Contains("AnduinOS 3 Pro", decoded, StringComparison.Ordinal);
        Assert.Contains("paddle.net", decoded, StringComparison.Ordinal);
        Assert.Contains("25-min urgent", decoded, StringComparison.Ordinal);
        Assert.Contains("href=\"/MySupport\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://www.anduinos.com/terms.html#11-anduinos-pro-purchases-and-official-support\"", html, StringComparison.Ordinal);
        Assert.Contains("25-minute initial response target", decoded, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"canonical\" href=\"https://licenses.anduinos.com/Buy\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:type\" content=\"product\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"product:brand\" content=\"AnduinOS\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"product:availability\" content=\"in stock\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"product:price:amount\" content=\"29.00\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"product:price:currency\" content=\"USD\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale\" content=\"en_US\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale:alternate\" content=\"zh_CN\" />", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<meta property=\"og:locale:alternate\" content=\"en_US\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:site_name\" content=\"AnduinOS License Center\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"Buy AnduinOS 2 Pro\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image\" content=\"https://licenses.anduinos.com/images/og-buy.png\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:type\" content=\"image/png\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:width\" content=\"1200\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:image:height\" content=\"630\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:card\" content=\"summary_large_image\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:title\" content=\"Buy AnduinOS 2 Pro\" />", html, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:image\" content=\"https://licenses.anduinos.com/images/og-buy.png\" />", html, StringComparison.Ordinal);
        Assert.Contains("<script type=\"application/ld+json\">", html, StringComparison.Ordinal);
        Assert.Contains("\"@type\": \"Product\"", html, StringComparison.Ordinal);
        Assert.Contains("\"inLanguage\": \"en-US\"", html, StringComparison.Ordinal);
        Assert.Contains("\"price\": \"29.00\"", html, StringComparison.Ordinal);
        Assert.Contains("\"priceCurrency\": \"USD\"", html, StringComparison.Ordinal);
        Assert.Contains("\"@type\": \"UnitPriceSpecification\"", html, StringComparison.Ordinal);
        Assert.Contains("\"valueAddedTaxIncluded\": false", html, StringComparison.Ordinal);

        // Verify HEAD /Buy returns 200 OK (not 405 Method Not Allowed) for social link unfurlers.
        using var headReq = new HttpRequestMessage(HttpMethod.Head, "/Buy");
        using var headResp = await Http.SendAsync(headReq);
        Assert.AreEqual(HttpStatusCode.OK, headResp.StatusCode);

        // Verify Simplified Chinese /Buy renders localized title, og:locale, og:locale:alternate, og:site_name, og:title, and og:description.
        using var zhReq = new HttpRequestMessage(HttpMethod.Get, "/Buy");
        zhReq.Headers.AcceptLanguage.ParseAdd("zh-CN");
        using var zhResp = await Http.SendAsync(zhReq);
        zhResp.EnsureSuccessStatusCode();
        var zhRawHtml = await zhResp.Content.ReadAsStringAsync();
        var zhDecoded = WebUtility.HtmlDecode(zhRawHtml);
        Assert.Contains("<title>购买 AnduinOS 2 Pro | AnduinOS 许可中心</title>", zhDecoded, StringComparison.Ordinal);
        Assert.DoesNotContain("Licensing Center", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale\" content=\"zh_CN\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:locale:alternate\" content=\"en_US\" />", zhDecoded, StringComparison.Ordinal);
        Assert.DoesNotContain("<meta property=\"og:locale:alternate\" content=\"zh_CN\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:site_name\" content=\"AnduinOS 许可中心\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta property=\"og:title\" content=\"购买 AnduinOS 2 Pro\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("<meta name=\"twitter:title\" content=\"购买 AnduinOS 2 Pro\" />", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("\"inLanguage\": \"zh-CN\"", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("更多可能，同样自由", zhDecoded, StringComparison.Ordinal);
        var ldStart = zhRawHtml.IndexOf("<script type=\"application/ld+json\">", StringComparison.Ordinal);
        Assert.IsGreaterThanOrEqualTo(0, ldStart);
        var ldContentStart = ldStart + "<script type=\"application/ld+json\">".Length;
        var ldEnd = zhRawHtml.IndexOf("</script>", ldContentStart, StringComparison.Ordinal);
        Assert.IsGreaterThan(ldContentStart, ldEnd);
        using (var ldDoc = System.Text.Json.JsonDocument.Parse(zhRawHtml[ldContentStart..ldEnd]))
        {
            Assert.AreEqual("zh-CN", ldDoc.RootElement.GetProperty("inLanguage").GetString());
            Assert.Contains("一次性买断，覆盖整个 AnduinOS 2.x 系列版本", ldDoc.RootElement.GetProperty("description").GetString() ?? string.Empty);
        }
        Assert.Contains("href=\"https://docs.anduinos.com\"", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("pro-buy-price-row\" dir=\"ltr\"", zhDecoded, StringComparison.Ordinal);
        Assert.DoesNotContain("lp-rtl-flip", zhDecoded, StringComparison.Ordinal);
        Assert.Contains("lp-navbar-actions", zhDecoded, StringComparison.Ordinal);

        using var ogImageResp = await Http.GetAsync("/images/og-buy.png");
        ogImageResp.EnsureSuccessStatusCode();
        Assert.AreEqual("image/png", ogImageResp.Content.Headers.ContentType?.MediaType);

        using var faviconResp = await Http.GetAsync("/favicon.ico");
        faviconResp.EnsureSuccessStatusCode();
        Assert.IsTrue((await faviconResp.Content.ReadAsByteArrayAsync()).Length > 100);
    }

    [TestMethod]
    public async Task GetRobotsAndSitemapXmlExposePublicPagesAndExcludePrivateRoutes()
    {
        var robotsResp = await Http.GetAsync("/robots.txt");
        robotsResp.EnsureSuccessStatusCode();
        Assert.AreEqual("text/plain", robotsResp.Content.Headers.ContentType?.MediaType);
        var robots = await robotsResp.Content.ReadAsStringAsync();
        Assert.Contains("User-agent: *", robots, StringComparison.Ordinal);
        Assert.Contains("Disallow: /Account/", robots, StringComparison.Ordinal);
        Assert.Contains("Disallow: /MySupport/", robots, StringComparison.Ordinal);
        Assert.Contains("Sitemap:", robots, StringComparison.Ordinal);
        Assert.Contains("/sitemap.xml", robots, StringComparison.Ordinal);

        var sitemapResp = await Http.GetAsync("/sitemap.xml");
        sitemapResp.EnsureSuccessStatusCode();
        Assert.AreEqual("application/xml", sitemapResp.Content.Headers.ContentType?.MediaType);
        var sitemap = await sitemapResp.Content.ReadAsStringAsync();
        var doc = System.Xml.Linq.XDocument.Parse(sitemap);
        var locs = doc.Descendants()
            .Where(e => e.Name.LocalName == "loc")
            .Select(e => e.Value)
            .ToArray();
        Assert.AreEqual(2, locs.Length);
        Assert.IsTrue(locs.Any(u => u.EndsWith("/", StringComparison.Ordinal)), "Expected root URL in sitemap.");
        Assert.IsTrue(locs.Any(u => u.EndsWith("/Buy", StringComparison.Ordinal)), "Expected /Buy URL in sitemap.");
        Assert.DoesNotContain("/Account", sitemap, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/Manage", sitemap, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/MySupport", sitemap, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/Licenses", sitemap, StringComparison.OrdinalIgnoreCase);
    }
}
