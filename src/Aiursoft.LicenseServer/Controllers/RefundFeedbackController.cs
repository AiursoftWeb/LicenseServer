using System.Globalization;
using Aiursoft.LicenseServer.Models.RefundFeedbackViewModels;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Commerce;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Microsoft.Net.Http.Headers;

namespace Aiursoft.LicenseServer.Controllers;

[AllowAnonymous]
[LimitPerMin]
public class RefundFeedbackController(
    RefundFeedbackService feedbackService,
    IStringLocalizer<RefundFeedbackController> localizer) : Controller
{
    [HttpGet("/RefundFeedback")]
    public IActionResult MissingToken()
    {
        ApplyNoStoreNoIndexHeaders();
        var model = new IndexViewModel
        {
            TokenStatus = RefundFeedbackTokenStatus.Invalid
        };
        return this.SimpleView(model, nameof(Index));
    }

    [HttpGet("/RefundFeedback/{token}")]
    public async Task<IActionResult> Index(string token, CancellationToken cancellationToken)
    {
        ApplyNoStoreNoIndexHeaders();
        var submittedNow = TempData["RefundFeedbackSubmitted"] as bool? == true;
        if (submittedNow)
        {
            return this.SimpleView(new IndexViewModel
            {
                SubmittedSuccessfully = true,
                TokenStatus = RefundFeedbackTokenStatus.AlreadySubmitted
            });
        }

        var inspection = await feedbackService.InspectTokenAsync(token, cancellationToken: cancellationToken);
        var model = new IndexViewModel
        {
            Token = token,
            TokenStatus = inspection.Status
        };
        return this.SimpleView(model);
    }

    [HttpPost("/RefundFeedback/{token}")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Index(string token, IndexViewModel model, CancellationToken cancellationToken)
    {
        ApplyNoStoreNoIndexHeaders();
        var result = await feedbackService.SubmitFeedbackAsync(
            rawToken: token,
            selectedReasonKeys: model.SelectedReasons,
            comment: model.Comment,
            optionalContactEmail: model.OptionalContactEmail,
            honeypotWebsite: model.Website,
            uiLocale: CultureInfo.CurrentUICulture.Name,
            cancellationToken: cancellationToken);

        if (result.Success)
        {
            TempData["RefundFeedbackSubmitted"] = true;
            return RedirectToAction(nameof(Index), new { token });
        }

        model.Token = token;
        model.TokenStatus = result.Code switch
        {
            RefundFeedbackSubmitCode.AlreadySubmitted => RefundFeedbackTokenStatus.AlreadySubmitted,
            RefundFeedbackSubmitCode.ExpiredToken => RefundFeedbackTokenStatus.Expired,
            RefundFeedbackSubmitCode.InvalidToken => RefundFeedbackTokenStatus.Invalid,
            _ => RefundFeedbackTokenStatus.Valid
        };
        model.ErrorMessage = result.Code switch
        {
            RefundFeedbackSubmitCode.EmptyFeedback => localizer["Please select at least one reason or write a brief comment before submitting."].Value,
            RefundFeedbackSubmitCode.CommentTooLong => localizer["Your feedback cannot exceed 5,000 characters."].Value,
            RefundFeedbackSubmitCode.InvalidContactEmail => localizer["Please enter a valid email address, or leave the contact field blank to stay completely anonymous."].Value,
            RefundFeedbackSubmitCode.ContactEmailTooLong => localizer["Contact email address is too long."].Value,
            _ => null
        };

        return this.SimpleView(model);
    }

    private void ApplyNoStoreNoIndexHeaders()
    {
        Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        Response.Headers.Pragma = "no-cache";
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        Response.Headers.AppendCommaSeparatedValues(HeaderNames.Vary, HeaderNames.AcceptLanguage);
    }
}
