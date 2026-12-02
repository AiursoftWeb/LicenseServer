using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.HomeViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "AnduinOS License Center";
    }

    public bool PoolInitiated { get; set; }
    public string ProductEdition { get; set; } = "anduinos-pro-2";
    public int TotalCodes { get; set; }
    public string SigningKeyId { get; set; } = string.Empty;
    public string SigningPublicKeyBase64 { get; set; } = string.Empty;
    public string ArchiveSha256 { get; set; } = string.Empty;
    public bool HashIndexLoaded { get; set; }
    public long HashIndexMemoryBytes { get; set; }
}
