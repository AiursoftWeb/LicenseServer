using Aiursoft.LicenseServer.Models.HomeViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Mvc;

namespace Aiursoft.LicenseServer.Controllers;

[LimitPerMin]
public class HomeController : Controller
{
    public IActionResult Index()
    {
        var model = new IndexViewModel
        {
            IsSignedIn = User.Identity?.IsAuthenticated == true
        };
        return this.SimpleView(model);
    }
}
