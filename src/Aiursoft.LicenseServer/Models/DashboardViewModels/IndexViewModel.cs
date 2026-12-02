using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.DashboardViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Dashboard";
    }

    public bool PoolInitiated { get; set; }
    public string ProductEdition { get; set; } = "anduinos-pro-2";
    public int TotalCodes { get; set; }
    public string SigningKeyId { get; set; } = string.Empty;
    public string ArchiveSha256 { get; set; } = string.Empty;
    public bool HashIndexLoaded { get; set; }
    public int HashIndexCount { get; set; }
    public long HashIndexMemoryBytes { get; set; }
    public bool CanReadAllLicenses { get; set; }
}
