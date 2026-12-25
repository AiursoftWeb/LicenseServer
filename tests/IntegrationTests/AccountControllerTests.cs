using System.Net;

namespace Aiursoft.LicenseServer.Tests.IntegrationTests;

[TestClass]
public class AccountControllerTests : TestBase
{
    [TestMethod]
    public async Task GetLogin()
    {
        var url = "/Account/Login";
        var response = await Http.GetAsync(url);
        response.EnsureSuccessStatusCode();
    }

    [TestMethod]
    public async Task GetRegister()
    {
        var url = "/Account/Register";
        var response = await Http.GetAsync(url);
        response.EnsureSuccessStatusCode();
    }

    [TestMethod]
    public async Task RegisterFailure()
    {
        // Invalid model (empty email)
        var response = await PostForm("/Account/Register", new Dictionary<string, string>
        {
            { "Email", "" },
            { "Password", "Password123!" },
            { "ConfirmPassword", "Password123!" }
        });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task RegisterDuplicateUserName()
    {
        // First registration
        var email1 = $"user-{Guid.NewGuid()}@a.com";
        await PostForm("/Account/Register", new Dictionary<string, string>
        {
            { "Email", email1 },
            { "Password", "Password123!" },
            { "ConfirmPassword", "Password123!" }
        });

        // Second registration with same prefix but different domain
        var email2 = email1.Split('@')[0] + "@b.com";
        var response = await PostForm("/Account/Register", new Dictionary<string, string>
        {
            { "Email", email2 },
            { "Password", "Password123!" },
            { "ConfirmPassword", "Password123!" }
        });

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("The username already exists. Please try another username.", html);
    }

    [TestMethod]
    public async Task ExternalLoginCallbackRemoteErrorSurvivesRedirectAndIsLocalized()
    {
        // 1. Default English
        var enCallback = await Http.GetAsync("/Account/ExternalLoginCallback?remoteError=access_denied");
        AssertRedirect(enCallback, "/Account/Login");
        var enLogin = await Http.GetAsync("/Account/Login");
        enLogin.EnsureSuccessStatusCode();
        var enHtml = WebUtility.HtmlDecode(await enLogin.Content.ReadAsStringAsync());
        Assert.Contains("Error from external provider: access_denied", enHtml, StringComparison.Ordinal);

        // 2. Simplified Chinese (zh-CN)
        using var zhCallbackReq = new HttpRequestMessage(HttpMethod.Get, "/Account/ExternalLoginCallback?remoteError=access_denied");
        zhCallbackReq.Headers.AcceptLanguage.ParseAdd("zh-CN");
        using var zhCallback = await Http.SendAsync(zhCallbackReq);
        AssertRedirect(zhCallback, "/Account/Login");

        using var zhLoginReq = new HttpRequestMessage(HttpMethod.Get, "/Account/Login");
        zhLoginReq.Headers.AcceptLanguage.ParseAdd("zh-CN");
        using var zhLogin = await Http.SendAsync(zhLoginReq);
        zhLogin.EnsureSuccessStatusCode();
        var zhHtml = WebUtility.HtmlDecode(await zhLogin.Content.ReadAsStringAsync());
        Assert.Contains("外部登录提供商返回错误：access_denied", zhHtml, StringComparison.Ordinal);
    }
}
