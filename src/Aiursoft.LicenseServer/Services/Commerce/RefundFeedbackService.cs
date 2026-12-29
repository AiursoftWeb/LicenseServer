using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Services.Commerce;

public enum RefundFeedbackTokenStatus
{
    Valid = 0,
    Invalid = 1,
    Expired = 2,
    AlreadySubmitted = 3
}

public enum RefundFeedbackSubmitCode
{
    Submitted = 0,
    InvalidToken = 1,
    ExpiredToken = 2,
    AlreadySubmitted = 3,
    EmptyFeedback = 4,
    CommentTooLong = 5,
    InvalidContactEmail = 6,
    ContactEmailTooLong = 7
}

public sealed record RefundFeedbackTokenInspection(
    RefundFeedbackTokenStatus Status,
    string? PreferredLocale = null);

public sealed record RefundFeedbackSubmitResult(
    bool Success,
    RefundFeedbackSubmitCode Code,
    int? FeedbackId = null);

public sealed record RefundFeedbackReasonOption(string Key, string EnglishLabel);

public class RefundFeedbackService(
    TemplateDbContext db,
    ILogger<RefundFeedbackService> logger,
    ServiceTaskQueue? taskQueue = null) : IScopedDependency
{
    public const int TokenExpiryDays = 30;
    public const int MinTokenLength = 32;
    public const int MaxCommentLength = 5000;
    public const int MaxContactEmailLength = 256;
    public const string RefundFeedbackAlertQueueName = "Refund Feedback Alerts";

    public static readonly IReadOnlyList<RefundFeedbackReasonOption> ReasonOptions =
    [
        new("activation_or_install", "Activation or installation issue"),
        new("account_or_portal", "Account registration or license portal was confusing"),
        new("hardware_or_software_compat", "Hardware or software compatibility"),
        new("support_hard_to_find", "Could not find support when needed"),
        new("just_testing", "Just testing / no longer needed"),
        new("other", "Other")
    ];

    private static readonly Dictionary<string, string> ReasonLabelByKey = ReasonOptions
        .ToDictionary(o => o.Key, o => o.EnglishLabel, StringComparer.OrdinalIgnoreCase);

    public static bool IsFraudRefundReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return false;
        }

        return reason.Contains("fraud", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("stolen", StringComparison.OrdinalIgnoreCase) ||
               reason.Contains("unauthorized", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ComputeTokenHash(string? rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return null;
        }

        var trimmed = rawToken.Trim();
        if (trimmed.Length < MinTokenLength || trimmed.Length > 128)
        {
            return null;
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return Convert.ToHexStringLower(hashBytes);
    }

    public static IReadOnlyList<string> ParseReasonKeys(string? storedReasonTags)
    {
        if (string.IsNullOrWhiteSpace(storedReasonTags))
        {
            return [];
        }

        return storedReasonTags
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(k => ReasonLabelByKey.ContainsKey(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string GetEnglishLabel(string reasonKey) =>
        ReasonLabelByKey.TryGetValue(reasonKey, out var label) ? label : reasonKey;

    /// <summary>
    /// Read-only inspection of a refund feedback token. Never mutates or consumes the token on GET
    /// so corporate email link scanners and prefetchers cannot invalidate a customer's link.
    /// </summary>
    public async Task<RefundFeedbackTokenInspection> InspectTokenAsync(
        string? rawToken,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var tokenHash = ComputeTokenHash(rawToken);
        if (tokenHash == null)
        {
            return new RefundFeedbackTokenInspection(RefundFeedbackTokenStatus.Invalid);
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var order = await db.CommerceOrders
            .AsNoTracking()
            .Where(o => o.RefundFeedbackTokenHash == tokenHash)
            .Select(o => new
            {
                o.RefundFeedbackSubmittedAtUtc,
                o.RefundFeedbackTokenExpiresAtUtc,
                o.CustomerLocale
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (order == null)
        {
            return new RefundFeedbackTokenInspection(RefundFeedbackTokenStatus.Invalid);
        }

        var preferredLocale = OrderEmailService.NormalizeLocale(order.CustomerLocale);
        if (order.RefundFeedbackSubmittedAtUtc.HasValue)
        {
            return new RefundFeedbackTokenInspection(RefundFeedbackTokenStatus.AlreadySubmitted, preferredLocale);
        }

        if (!order.RefundFeedbackTokenExpiresAtUtc.HasValue || order.RefundFeedbackTokenExpiresAtUtc.Value <= now)
        {
            return new RefundFeedbackTokenInspection(RefundFeedbackTokenStatus.Expired, preferredLocale);
        }

        return new RefundFeedbackTokenInspection(RefundFeedbackTokenStatus.Valid, preferredLocale);
    }

    public async Task<RefundFeedbackSubmitResult> SubmitFeedbackAsync(
        string? rawToken,
        IEnumerable<string>? selectedReasonKeys,
        string? comment,
        string? optionalContactEmail,
        string? honeypotWebsite = null,
        string? uiLocale = null,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        // Silent honeypot defense against naive form bots.
        if (!string.IsNullOrWhiteSpace(honeypotWebsite))
        {
            return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.InvalidToken);
        }

        var tokenHash = ComputeTokenHash(rawToken);
        if (tokenHash == null)
        {
            return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.InvalidToken);
        }

        var normalizedReasons = (selectedReasonKeys ?? [])
            .Select(k => k.Trim().ToLowerInvariant())
            .Where(k => ReasonLabelByKey.ContainsKey(k))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var trimmedComment = (comment ?? string.Empty).Trim();
        if (trimmedComment.Length > MaxCommentLength)
        {
            return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.CommentTooLong);
        }

        if (normalizedReasons.Count == 0 && string.IsNullOrWhiteSpace(trimmedComment))
        {
            return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.EmptyFeedback);
        }

        string? cleanContactEmail = null;
        var trimmedEmail = optionalContactEmail?.Trim();
        if (!string.IsNullOrEmpty(trimmedEmail))
        {
            if (trimmedEmail.Length > MaxContactEmailLength)
            {
                return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.ContactEmailTooLong);
            }

            if (!MailAddress.TryCreate(trimmedEmail, out var parsed) ||
                !parsed.Address.Equals(trimmedEmail, StringComparison.OrdinalIgnoreCase) ||
                !trimmedEmail.Contains('.'))
            {
                return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.InvalidContactEmail);
            }

            cleanContactEmail = trimmedEmail;
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var order = await db.CommerceOrders
            .FirstOrDefaultAsync(o => o.RefundFeedbackTokenHash == tokenHash, cancellationToken);
        if (order == null)
        {
            return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.InvalidToken);
        }

        if (order.RefundFeedbackSubmittedAtUtc.HasValue)
        {
            return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.AlreadySubmitted);
        }

        if (!order.RefundFeedbackTokenExpiresAtUtc.HasValue || order.RefundFeedbackTokenExpiresAtUtc.Value <= now)
        {
            return new RefundFeedbackSubmitResult(false, RefundFeedbackSubmitCode.ExpiredToken);
        }

        var effectiveLocale = OrderEmailService.NormalizeLocale(uiLocale)
                              ?? OrderEmailService.NormalizeLocale(CultureInfo.CurrentUICulture.Name)
                              ?? OrderEmailService.NormalizeLocale(order.CustomerLocale)
                              ?? "en-US";

        // Consume the single-use token on the order while keeping the saved feedback row physically anonymous:
        // NO OrderId, NO UserId, NO billing email, and NO IP address are stored in RefundFeedbacks.
        order.RefundFeedbackSubmittedAtUtc = now;
        order.RefundFeedbackTokenHash = null;
        order.UpdatedAtUtc = now;

        var feedback = new RefundFeedback
        {
            SubmittedAtUtc = now,
            Locale = effectiveLocale,
            ReasonTags = string.Join(",", normalizedReasons),
            Comment = trimmedComment,
            OptionalContactEmail = cleanContactEmail
        };

        db.RefundFeedbacks.Add(feedback);
        await db.SaveChangesAsync(cancellationToken);

        var englishLabels = normalizedReasons.Select(GetEnglishLabel).ToList();
        EnqueueFeedbackAlert(feedback.Id, now, effectiveLocale, englishLabels, trimmedComment, cleanContactEmail);

        return new RefundFeedbackSubmitResult(true, RefundFeedbackSubmitCode.Submitted, feedback.Id);
    }

    private void EnqueueFeedbackAlert(
        int feedbackId,
        DateTime submittedAtUtc,
        string locale,
        IReadOnlyList<string> reasonLabels,
        string comment,
        string? optionalContactEmail)
    {
        if (taskQueue == null)
        {
            return;
        }

        try
        {
            taskQueue.QueueWithDependency<CommerceAlertService>(
                queueName: RefundFeedbackAlertQueueName,
                taskName: $"Notify AlertCenter (Sev2) of anonymous refund feedback #{feedbackId}",
                task: alertService => alertService.TryNotifyRefundFeedbackSubmittedAsync(
                    feedbackId,
                    submittedAtUtc,
                    locale,
                    reasonLabels,
                    comment,
                    optionalContactEmail));
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to enqueue AlertCenter Sev2 notification for anonymous RefundFeedback #{FeedbackId}.",
                feedbackId);
        }
    }
}
