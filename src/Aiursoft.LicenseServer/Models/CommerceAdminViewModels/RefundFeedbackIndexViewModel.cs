using Aiursoft.LicenseServer.Entities;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.CommerceAdminViewModels;

public class RefundFeedbackIndexViewModel : UiStackLayoutViewModel
{
    public RefundFeedbackIndexViewModel()
    {
        PageTitle = "Refund Feedback";
    }

    public List<RefundFeedback> Feedbacks { get; set; } = [];

    public int TotalCount { get; set; }

    public int WithContactEmailCount { get; set; }

    public Dictionary<string, int> ReasonCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool CanReadAllLicenses { get; set; }
}
