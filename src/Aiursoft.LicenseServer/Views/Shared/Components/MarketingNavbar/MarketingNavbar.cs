using Aiursoft.LicenseServer.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.FileStorage;

namespace Aiursoft.LicenseServer.Views.Shared.Components.MarketingNavbar;

public class MarketingNavbar(
    GlobalSettingsService globalSettingsService,
    StorageService storageService,
    IStringLocalizer<ViewModelArgsInjector> localizer) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync(MarketingNavbarViewModel? model = null)
    {
        model ??= new MarketingNavbarViewModel();
        var rawProjectName = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectName);
        model.ProjectName = ViewModelArgsInjector.ResolveLocalizedProjectName(rawProjectName, localizer);
        var logoPath = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectLogo);
        if (!string.IsNullOrWhiteSpace(logoPath))
        {
            model.LogoUrl = storageService.RelativePathToInternetUrl(logoPath, HttpContext);
        }
        return View(model);
    }
}
