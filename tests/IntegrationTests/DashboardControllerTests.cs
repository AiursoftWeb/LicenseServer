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
        Assert.Contains("/archive/pro-public.key", html);
        Assert.Contains("https://www.anduinos.com/terms.html", html);
        Assert.Contains("https://www.anduinos.com/privacy.html", html);
        Assert.Contains("https://www.anduinos.com/refund.html", html);
        Assert.DoesNotContain("where we start the voyager", html);
    }
}
