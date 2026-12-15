using Aiursoft.LicenseServer.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.LicensesViewModels;

public class PreviewMotherboardStat
{
    public string MotherboardModel { get; set; } = string.Empty;

    public int DeviceCount { get; set; }
}

public class PreviewViewModel : UiStackLayoutViewModel
{
    public PreviewViewModel()
    {
        PageTitle = "Preview Activations";
    }

    public bool AllowPreviewActivationCode { get; set; }

    public string PreviewActivationCodeDisplay { get; set; } = string.Empty;

    public int PreviewDurationDays { get; set; }

    public int TotalUniqueDevices { get; set; }

    public int ActiveDevicesCount { get; set; }

    public int ExpiredDevicesCount { get; set; }

    public int TotalActivationEvents { get; set; }

    public int NewLast24HoursCount { get; set; }

    public int NewLast7DaysCount { get; set; }

    public List<PreviewMotherboardStat> TopMotherboards { get; set; } = [];

    public List<PreviewActivation> Activations { get; set; } = [];

    public string? SearchQuery { get; set; }

    public string StatusFilter { get; set; } = "all";

    public int CurrentPage { get; set; } = 1;

    public int PageSize { get; set; } = 50;

    public int FilteredCount { get; set; }

    public int TotalPages => PageSize > 0 ? Math.Max(1, (int)Math.Ceiling((double)FilteredCount / PageSize)) : 1;

    public DateTime NowUtc { get; set; } = DateTime.UtcNow;
}
