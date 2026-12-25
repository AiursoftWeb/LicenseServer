using Aiursoft.LicenseServer.Models.HomeViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Aiursoft.LicenseServer.Controllers;

[LimitPerMin]
public class HomeController : Controller
{
    [HttpGet]
    [HttpHead]
    public IActionResult Index()
    {
        Response.Headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.AcceptLanguage);
        var model = new IndexViewModel
        {
            IsSignedIn = User.Identity?.IsAuthenticated == true
        };
        return this.SimpleView(model);
    }
}
