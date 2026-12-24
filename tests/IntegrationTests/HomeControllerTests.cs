namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class HomeControllerTests : TestBase
{
    [TestMethod]
    public async Task GetIndex()
    {
        var url = "/";
        var response = await Http.GetAsync(url);
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync();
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
    }

    [TestMethod]
    public async Task GetBuyPageLegalLinksAndComplianceCopy()
    {
        var response = await Http.GetAsync("/Buy");
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync();
        var decoded = System.Net.WebUtility.HtmlDecode(html);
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
    }
}
