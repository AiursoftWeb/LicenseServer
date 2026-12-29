using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.LicenseServer.Models.RefundFeedbackViewModels;

public class IndexViewModel : UiStackLayoutViewModel
{
    public IndexViewModel()
    {
        PageTitle = "Anonymous Refund Feedback";
    }

    public string Token { get; set; } = string.Empty;

    public RefundFeedbackTokenStatus TokenStatus { get; set; } = RefundFeedbackTokenStatus.Invalid;

    public bool SubmittedSuccessfully { get; set; }

    public List<string> SelectedReasons { get; set; } = [];

    public string Comment { get; set; } = string.Empty;

    public string? OptionalContactEmail { get; set; }

    public string? Website { get; set; }

    public string? ErrorMessage { get; set; }
}
