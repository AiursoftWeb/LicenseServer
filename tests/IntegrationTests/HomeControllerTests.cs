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

        // Consumer landing page must stay jargon-free
        Assert.DoesNotContain("Ed25519", html);
        Assert.DoesNotContain("SHA-256", html);
        Assert.DoesNotContain("Cryptographic", html);
        Assert.DoesNotContain("BouncyCastle", html);
        Assert.DoesNotContain("/archive/pro-public.key", html);
        Assert.DoesNotContain("/archive/licenses.bin", html);
        Assert.DoesNotContain("Stop Coding Boilerplate", html);
        Assert.DoesNotContain("template-docs.aiursoft.com", html);
    }
}
