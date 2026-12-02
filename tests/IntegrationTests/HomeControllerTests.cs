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
        Assert.Contains("/archive/pro-public.key", html);
        Assert.Contains("https://www.anduinos.com/terms.html", html);
        Assert.Contains("https://www.anduinos.com/privacy.html", html);
        Assert.Contains("https://www.anduinos.com/refund.html", html);
        Assert.DoesNotContain("Stop Coding Boilerplate", html);
        Assert.DoesNotContain("template-docs.aiursoft.com", html);
    }
}
