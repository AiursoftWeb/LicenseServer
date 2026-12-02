using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.HomeViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "AnduinOS License Center";
    }

    public bool IsSignedIn { get; set; }
}
