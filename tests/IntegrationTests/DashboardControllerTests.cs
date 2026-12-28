namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class DashboardControllerTests : TestBase
{
    [TestMethod]
    public async Task GetIndex()
    {
        var url = "/Dashboard/Index";
        var response = await Http.GetAsync(url);
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("AnduinOS License Center", html);
        Assert.Contains("https://www.anduinos.com/terms.html", html);
        Assert.Contains("https://www.anduinos.com/privacy.html", html);
        Assert.Contains("https://www.anduinos.com/refund.html", html);

        // Consumer dashboard must stay free of cryptographic/backend jargon
        Assert.DoesNotContain("Ed25519", html);
        Assert.DoesNotContain("BouncyCastle", html);
        Assert.DoesNotContain("Hash Filter", html);
        Assert.DoesNotContain("/archive/pro-public.key", html);
        Assert.DoesNotContain("where we start the voyager", html);
    }

    [TestMethod]
    public async Task GetIndexWhenSignedInShowsPersonalOverview()
    {
        await RegisterAndLoginAsync();

        var response = await Http.GetAsync("/Dashboard/Index");
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Your Devices", html);
        Assert.Contains("Official Support", html);
        Assert.Contains("Link Existing Activation Code", html);
        Assert.DoesNotContain("Ed25519", html);
        Assert.DoesNotContain("BouncyCastle", html);
        Assert.DoesNotContain("SHA-256", html);
        Assert.DoesNotContain("License Pool", html);
    }
}
