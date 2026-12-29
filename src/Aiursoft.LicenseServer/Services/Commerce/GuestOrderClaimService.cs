using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Services.Commerce;

public sealed record LocalOrderHintInput(
    string? TransactionId,
    string? ClaimToken);

public sealed record ClaimableOrderCandidate(
    int OrderId,
    string ProductEdition,
    int Quantity,
    DateTime CreatedAtUtc,
    string MaskedEmail,
    bool IsSandbox,
    bool MatchedViaPayerEmail,
    int ActiveDeviceCount);

public sealed record LocalHintCandidate(
    int OrderId,
    string TransactionId,
    string ProductEdition,
    int Quantity,
    DateTime CreatedAtUtc,
    string MaskedEmail,
    bool HasCheckoutEmail,
    bool IsSandbox,
    int ActiveDeviceCount,
    bool AlreadyMatchedByUserEmail);

public sealed record LocalHintsInspectResult(
    List<LocalHintCandidate> Hints,
    List<string> StaleTransactionIds);

public sealed record PendingEmailClaimInfo(
    int OrderId,
    string Token,
    string ProductEdition,
    int Quantity,
    DateTime CreatedAtUtc,
    string MaskedEmail,
    bool IsSandbox,
    int ActiveDeviceCount);

public enum EmailClaimInspectStatus
{
    Valid = 0,
    InvalidOrExpired = 1,
    AlreadyBoundToCurrentUser = 2
}

public sealed record EmailClaimInspectResult(
    EmailClaimInspectStatus Status,
    PendingEmailClaimInfo? Claim = null);

public enum ClaimOperationStatus
{
    None = 0,
    Bound = 1,
    OtpSent = 2,
    AlreadyBoundToCurrentUser = 3,
    AlreadyBoundToAnotherAccount = 4,
    NotFound = 5,
    NoEmailAvailable = 6,
    NoUnboundLicenses = 7,
    CooldownActive = 8,
    RateLimitExceeded = 9,
    EmailDeliveryFailed = 10,
    InvalidOtpFormat = 11,
    NoActiveChallenge = 12,
    OtpExpired = 13,
    OtpLocked = 14,
    InvalidOtp = 15,
    Dismissed = 16
}

public sealed record ClaimOperationResult(
    bool Success,
    ClaimOperationStatus Status,
    string? MaskedEmail = null,
    int BoundLicenseCount = 0,
    int? AttemptsRemaining = null,
    int? RetryAfterSeconds = null);

public class GuestOrderClaimService(
    TemplateDbContext db,
    OrderEmailService orderEmailService,
    ILogger<GuestOrderClaimService> logger) : IScopedDependency
{
    public static readonly TimeSpan OtpExpiry = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan OtpResendCooldown = TimeSpan.FromSeconds(60);
    public const int MaxOtpSendsPerHourPerUser = 5;
    public const int MaxOtpSendsPerHourPerOrder = 5;
    public const int MaxOtpAttemptsPerChallenge = 5;
    public const int MaxLocalHintsPerRequest = 5;

    private static readonly SemaphoreSlim OrderClaimLock = new(1, 1);

    public static string MaskEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return string.Empty;
        }

        var trimmed = email.Trim();
        var atIndex = trimmed.IndexOf('@');
        if (atIndex <= 0 || atIndex >= trimmed.Length - 1)
        {
            return "***";
        }

        var local = trimmed[..atIndex];
        var domain = trimmed[(atIndex + 1)..];
        var maskedLocal = local.Length == 1
            ? "*"
            : $"{local[0]}***";
        return $"{maskedLocal}@{domain}";
    }

    public async Task<List<ClaimableOrderCandidate>> FindEmailMatchedUnclaimedOrdersAsync(
        User user,
        bool includeSandbox,
        CancellationToken cancellationToken = default)
    {
        var userEmail = user.Email?.Trim();
        if (string.IsNullOrWhiteSpace(userEmail))
        {
            return [];
        }

        var normalizedEmail = userEmail.ToLowerInvariant();
        var dismissedIds = (await db.UserDismissedOrderClaims
                .AsNoTracking()
                .Where(d => d.UserId == user.Id)
                .Select(d => d.CommerceOrderId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var orders = await db.CommerceOrders
            .AsNoTracking()
            .Where(o =>
                o.UserId == null &&
                o.Status == CommerceOrderStatus.Fulfilled &&
                (includeSandbox || o.Environment == CommerceEnvironment.Live) &&
                ((o.CustomerEmail != null && o.CustomerEmail.ToLower() == normalizedEmail) ||
                 (o.PayerEmail != null && o.PayerEmail.ToLower() == normalizedEmail)))
            .OrderByDescending(o => o.CreatedAtUtc)
            .Take(20)
            .ToListAsync(cancellationToken);

        orders = orders.Where(o => !dismissedIds.Contains(o.Id)).ToList();
        if (orders.Count == 0)
        {
            return [];
        }

        var stats = await LoadUnboundLicenseStatsAsync(orders.Select(o => o.Id).ToList(), cancellationToken);
        var candidates = new List<ClaimableOrderCandidate>();
        foreach (var order in orders)
        {
            if (!stats.TryGetValue(order.Id, out var stat) || stat.UnboundIssuedCount == 0)
            {
                continue;
            }

            var matchedCustomer = string.Equals(order.CustomerEmail?.Trim(), userEmail, StringComparison.OrdinalIgnoreCase);
            var matchedPayer = !matchedCustomer &&
                               string.Equals(order.PayerEmail?.Trim(), userEmail, StringComparison.OrdinalIgnoreCase);
            var matchedEmail = matchedPayer ? order.PayerEmail : order.CustomerEmail;

            candidates.Add(new ClaimableOrderCandidate(
                OrderId: order.Id,
                ProductEdition: order.ProductEdition,
                Quantity: order.Quantity,
                CreatedAtUtc: order.CreatedAtUtc,
                MaskedEmail: MaskEmail(matchedEmail),
                IsSandbox: order.Environment == CommerceEnvironment.Sandbox,
                MatchedViaPayerEmail: matchedPayer,
                ActiveDeviceCount: stat.ActiveDeviceCount));
        }

        return candidates;
    }

    public async Task<LocalHintsInspectResult> InspectLocalHintsAsync(
        User user,
        IReadOnlyList<LocalOrderHintInput>? rawHints,
        bool includeSandbox,
        CancellationToken cancellationToken = default)
    {
        if (rawHints == null || rawHints.Count == 0)
        {
            return new LocalHintsInspectResult([], []);
        }

        var stale = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanHints = new List<(string TransactionId, string ClaimToken)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var hint in rawHints.Take(MaxLocalHintsPerRequest))
        {
            var txId = hint.TransactionId?.Trim() ?? string.Empty;
            var token = hint.ClaimToken?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(txId))
            {
                continue;
            }

            if (!seen.Add(txId))
            {
                continue;
            }

            if (txId.Length > 128 || token.Length < PaddleWebhookService.MinClaimTokenLength)
            {
                stale.Add(txId);
                continue;
            }

            cleanHints.Add((txId, token));
        }

        if (cleanHints.Count == 0)
        {
            return new LocalHintsInspectResult([], stale.ToList());
        }

        var txIds = cleanHints.Select(h => h.TransactionId).ToList();
        var orders = await db.CommerceOrders
            .AsNoTracking()
            .Where(o => txIds.Contains(o.ProviderTransactionId))
            .ToListAsync(cancellationToken);

        var dismissedIds = (await db.UserDismissedOrderClaims
                .AsNoTracking()
                .Where(d => d.UserId == user.Id)
                .Select(d => d.CommerceOrderId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        var stats = orders.Count == 0
            ? new Dictionary<int, (int UnboundIssuedCount, int ActiveDeviceCount)>()
            : await LoadUnboundLicenseStatsAsync(orders.Select(o => o.Id).ToList(), cancellationToken);

        var userEmail = user.Email?.Trim();
        var validResults = new List<LocalHintCandidate>();
        foreach (var (txId, token) in cleanHints)
        {
            var order = orders.FirstOrDefault(o =>
                string.Equals(o.ProviderTransactionId, txId, StringComparison.Ordinal) &&
                (includeSandbox || o.Environment == CommerceEnvironment.Live));

            if (order == null ||
                order.UserId != null ||
                order.Status != CommerceOrderStatus.Fulfilled ||
                !PaddleWebhookService.VerifyClaimToken(order.ClaimTokenHash, token) ||
                dismissedIds.Contains(order.Id) ||
                !stats.TryGetValue(order.Id, out var stat) ||
                stat.UnboundIssuedCount == 0)
            {
                stale.Add(txId);
                continue;
            }

            var matchedByEmail = !string.IsNullOrWhiteSpace(userEmail) &&
                                 (string.Equals(order.CustomerEmail?.Trim(), userEmail, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(order.PayerEmail?.Trim(), userEmail, StringComparison.OrdinalIgnoreCase));

            validResults.Add(new LocalHintCandidate(
                OrderId: order.Id,
                TransactionId: order.ProviderTransactionId,
                ProductEdition: order.ProductEdition,
                Quantity: order.Quantity,
                CreatedAtUtc: order.CreatedAtUtc,
                MaskedEmail: MaskEmail(order.CustomerEmail),
                HasCheckoutEmail: !string.IsNullOrWhiteSpace(order.CustomerEmail),
                IsSandbox: order.Environment == CommerceEnvironment.Sandbox,
                ActiveDeviceCount: stat.ActiveDeviceCount,
                AlreadyMatchedByUserEmail: matchedByEmail));
        }

        return new LocalHintsInspectResult(validResults, stale.ToList());
    }

    public async Task<ClaimOperationResult> SendClaimOtpAsync(
        User user,
        int orderId,
        string? claimToken,
        string? uiLocale,
        bool includeSandbox,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        var oneHourAgo = now.AddHours(-1);

        string targetEmail;
        string productEdition;
        DateTime orderCreatedAtUtc;
        string? orderLocale;
        bool isSandbox;

        await OrderClaimLock.WaitAsync(cancellationToken);
        try
        {
            var order = await db.CommerceOrders
                .AsNoTracking()
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            if (order == null ||
                order.UserId != null ||
                order.Status != CommerceOrderStatus.Fulfilled ||
                (!includeSandbox && order.Environment == CommerceEnvironment.Sandbox))
            {
                return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
            }

            var userEmail = user.Email?.Trim();
            string? authorizedEmail = null;
            if (!string.IsNullOrWhiteSpace(userEmail))
            {
                if (string.Equals(order.CustomerEmail?.Trim(), userEmail, StringComparison.OrdinalIgnoreCase))
                {
                    authorizedEmail = order.CustomerEmail!.Trim();
                }
                else if (string.Equals(order.PayerEmail?.Trim(), userEmail, StringComparison.OrdinalIgnoreCase))
                {
                    authorizedEmail = order.PayerEmail!.Trim();
                }
            }

            if (authorizedEmail == null && PaddleWebhookService.VerifyClaimToken(order.ClaimTokenHash, claimToken))
            {
                authorizedEmail = order.CustomerEmail?.Trim();
                if (string.IsNullOrWhiteSpace(authorizedEmail))
                {
                    return new ClaimOperationResult(false, ClaimOperationStatus.NoEmailAvailable);
                }
            }

            if (string.IsNullOrWhiteSpace(authorizedEmail))
            {
                return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
            }

            var hasUnboundIssued = await db.LicenseCodes
                .AsNoTracking()
                .AnyAsync(c => c.CommerceOrderId == order.Id &&
                               c.Status == LicenseCodeStatus.Issued &&
                               c.OwnerUserId == null,
                    cancellationToken);
            if (!hasUnboundIssued)
            {
                return new ClaimOperationResult(false, ClaimOperationStatus.NoUnboundLicenses);
            }

            var latestForPair = await db.OrderClaimChallenges
                .AsNoTracking()
                .Where(c => c.CommerceOrderId == order.Id && c.UserId == user.Id)
                .OrderByDescending(c => c.CreatedAtUtc)
                .ThenByDescending(c => c.Id)
                .Select(c => (DateTime?)c.CreatedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);

            if (latestForPair.HasValue)
            {
                var elapsed = now - EnsureUtc(latestForPair.Value);
                if (elapsed < OtpResendCooldown)
                {
                    var retryAfter = Math.Max(1, (int)Math.Ceiling((OtpResendCooldown - elapsed).TotalSeconds));
                    return new ClaimOperationResult(
                        false,
                        ClaimOperationStatus.CooldownActive,
                        MaskedEmail: MaskEmail(authorizedEmail),
                        RetryAfterSeconds: retryAfter);
                }
            }

            var userRecentCount = await db.OrderClaimChallenges
                .AsNoTracking()
                .CountAsync(c => c.UserId == user.Id && c.CreatedAtUtc >= oneHourAgo, cancellationToken);
            var orderRecentCount = await db.OrderClaimChallenges
                .AsNoTracking()
                .CountAsync(c => c.CommerceOrderId == order.Id && c.CreatedAtUtc >= oneHourAgo, cancellationToken);
            if (userRecentCount >= MaxOtpSendsPerHourPerUser || orderRecentCount >= MaxOtpSendsPerHourPerOrder)
            {
                return new ClaimOperationResult(
                    false,
                    ClaimOperationStatus.RateLimitExceeded,
                    MaskedEmail: MaskEmail(authorizedEmail));
            }

            targetEmail = authorizedEmail;
            productEdition = order.ProductEdition;
            orderCreatedAtUtc = order.CreatedAtUtc;
            orderLocale = OrderEmailService.NormalizeLocale(uiLocale) ?? order.CustomerLocale;
            isSandbox = order.Environment == CommerceEnvironment.Sandbox;
        }
        finally
        {
            OrderClaimLock.Release();
        }

        var otpCode = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var emailResult = await orderEmailService.TrySendOrderClaimOtpEmailAsync(
            recipientEmail: targetEmail,
            otpCode: otpCode,
            productEdition: productEdition,
            orderCreatedAtUtc: orderCreatedAtUtc,
            customerLocale: orderLocale,
            isSandbox: isSandbox,
            cancellationToken: cancellationToken);

        if (!emailResult.Sent)
        {
            return new ClaimOperationResult(
                false,
                ClaimOperationStatus.EmailDeliveryFailed,
                MaskedEmail: MaskEmail(targetEmail));
        }

        var salt = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var hash = ComputeOtpHash(salt, otpCode);

        await OrderClaimLock.WaitAsync(cancellationToken);
        try
        {
            var olderChallenges = await db.OrderClaimChallenges
                .Where(c => c.CommerceOrderId == orderId && c.UserId == user.Id && c.ConsumedAtUtc == null)
                .ToListAsync(cancellationToken);
            foreach (var old in olderChallenges)
            {
                old.ConsumedAtUtc = now;
            }

            db.OrderClaimChallenges.Add(new OrderClaimChallenge
            {
                CommerceOrderId = orderId,
                UserId = user.Id,
                TargetEmail = targetEmail,
                CodeSalt = salt,
                CodeHash = hash,
                AttemptCount = 0,
                CreatedAtUtc = now,
                ExpiresAtUtc = now.Add(OtpExpiry)
            });

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            OrderClaimLock.Release();
        }

        return new ClaimOperationResult(
            Success: true,
            Status: ClaimOperationStatus.OtpSent,
            MaskedEmail: MaskEmail(targetEmail),
            RetryAfterSeconds: (int)OtpResendCooldown.TotalSeconds);
    }

    public async Task<ClaimOperationResult> VerifyClaimOtpAndBindAsync(
        User user,
        int orderId,
        string? rawOtpCode,
        string ipAddress,
        bool includeSandbox,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var normalizedOtp = NormalizeOtpCode(rawOtpCode);
        if (normalizedOtp == null)
        {
            return new ClaimOperationResult(false, ClaimOperationStatus.InvalidOtpFormat);
        }

        var now = nowUtc ?? DateTime.UtcNow;

        await OrderClaimLock.WaitAsync(cancellationToken);
        try
        {
            var order = await db.CommerceOrders
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            if (order == null || (!includeSandbox && order.Environment == CommerceEnvironment.Sandbox))
            {
                return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
            }

            if (order.UserId != null)
            {
                return string.Equals(order.UserId, user.Id, StringComparison.Ordinal)
                    ? new ClaimOperationResult(true, ClaimOperationStatus.AlreadyBoundToCurrentUser)
                    : new ClaimOperationResult(false, ClaimOperationStatus.AlreadyBoundToAnotherAccount);
            }

            if (order.Status != CommerceOrderStatus.Fulfilled)
            {
                return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
            }

            var challenge = await db.OrderClaimChallenges
                .Where(c => c.CommerceOrderId == orderId && c.UserId == user.Id && c.ConsumedAtUtc == null)
                .OrderByDescending(c => c.CreatedAtUtc)
                .ThenByDescending(c => c.Id)
                .FirstOrDefaultAsync(cancellationToken);

            if (challenge == null)
            {
                return new ClaimOperationResult(false, ClaimOperationStatus.NoActiveChallenge);
            }

            if (EnsureUtc(challenge.ExpiresAtUtc) <= now)
            {
                challenge.ConsumedAtUtc = now;
                await db.SaveChangesAsync(cancellationToken);
                return new ClaimOperationResult(false, ClaimOperationStatus.OtpExpired);
            }

            if (challenge.AttemptCount >= MaxOtpAttemptsPerChallenge)
            {
                challenge.ConsumedAtUtc = now;
                await db.SaveChangesAsync(cancellationToken);
                return new ClaimOperationResult(false, ClaimOperationStatus.OtpLocked, AttemptsRemaining: 0);
            }

            var candidateHash = ComputeOtpHash(challenge.CodeSalt, normalizedOtp);
            var matched = FixedTimeEqualsHex(challenge.CodeHash, candidateHash);
            if (!matched)
            {
                challenge.AttemptCount++;
                var remaining = Math.Max(0, MaxOtpAttemptsPerChallenge - challenge.AttemptCount);
                if (remaining == 0)
                {
                    challenge.ConsumedAtUtc = now;
                }

                await db.SaveChangesAsync(cancellationToken);
                return new ClaimOperationResult(
                    false,
                    remaining == 0 ? ClaimOperationStatus.OtpLocked : ClaimOperationStatus.InvalidOtp,
                    AttemptsRemaining: remaining);
            }

            challenge.ConsumedAtUtc = now;
            var boundCount = await BindOrderCoreAsync(
                order: order,
                userId: user.Id,
                ipAddress: ipAddress,
                auditAction: "ClaimedViaOtp",
                auditDetail: $"Order {order.ProviderTransactionId} claimed after email OTP verification to {MaskEmail(challenge.TargetEmail)}.",
                now: now,
                cancellationToken: cancellationToken);

            logger.LogInformation(
                "User {UserId} claimed CommerceOrder #{OrderId} ({TransactionId}) via OTP ({Count} license(s)).",
                user.Id, order.Id, order.ProviderTransactionId, boundCount);

            return new ClaimOperationResult(true, ClaimOperationStatus.Bound, BoundLicenseCount: boundCount);
        }
        finally
        {
            OrderClaimLock.Release();
        }
    }

    public async Task<EmailClaimInspectResult> InspectEmailClaimLinkAsync(
        User user,
        string? rawEmailClaim,
        bool includeSandbox,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseEmailClaim(rawEmailClaim, out var orderId, out var token))
        {
            return new EmailClaimInspectResult(EmailClaimInspectStatus.InvalidOrExpired);
        }

        var order = await db.CommerceOrders
            .AsNoTracking()
            .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

        if (order == null || (!includeSandbox && order.Environment == CommerceEnvironment.Sandbox))
        {
            return new EmailClaimInspectResult(EmailClaimInspectStatus.InvalidOrExpired);
        }

        if (order.UserId != null)
        {
            return string.Equals(order.UserId, user.Id, StringComparison.Ordinal)
                ? new EmailClaimInspectResult(EmailClaimInspectStatus.AlreadyBoundToCurrentUser)
                : new EmailClaimInspectResult(EmailClaimInspectStatus.InvalidOrExpired);
        }

        if (order.Status != CommerceOrderStatus.Fulfilled ||
            !PaddleWebhookService.VerifyClaimToken(order.EmailClaimTokenHash, token))
        {
            return new EmailClaimInspectResult(EmailClaimInspectStatus.InvalidOrExpired);
        }

        var stats = await LoadUnboundLicenseStatsAsync([order.Id], cancellationToken);
        if (!stats.TryGetValue(order.Id, out var stat) || stat.UnboundIssuedCount == 0)
        {
            return new EmailClaimInspectResult(EmailClaimInspectStatus.InvalidOrExpired);
        }

        return new EmailClaimInspectResult(
            EmailClaimInspectStatus.Valid,
            new PendingEmailClaimInfo(
                OrderId: order.Id,
                Token: token,
                ProductEdition: order.ProductEdition,
                Quantity: order.Quantity,
                CreatedAtUtc: order.CreatedAtUtc,
                MaskedEmail: MaskEmail(order.CustomerEmail),
                IsSandbox: order.Environment == CommerceEnvironment.Sandbox,
                ActiveDeviceCount: stat.ActiveDeviceCount));
    }

    public async Task<ClaimOperationResult> ClaimByEmailTokenAsync(
        User user,
        int orderId,
        string? rawToken,
        string ipAddress,
        bool includeSandbox,
        DateTime? nowUtc = null,
        CancellationToken cancellationToken = default)
    {
        var token = rawToken?.Trim() ?? string.Empty;
        if (orderId <= 0 || token.Length < PaddleWebhookService.MinClaimTokenLength)
        {
            return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
        }

        var now = nowUtc ?? DateTime.UtcNow;

        await OrderClaimLock.WaitAsync(cancellationToken);
        try
        {
            var order = await db.CommerceOrders
                .FirstOrDefaultAsync(o => o.Id == orderId, cancellationToken);

            if (order == null || (!includeSandbox && order.Environment == CommerceEnvironment.Sandbox))
            {
                return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
            }

            if (order.UserId != null)
            {
                return string.Equals(order.UserId, user.Id, StringComparison.Ordinal)
                    ? new ClaimOperationResult(true, ClaimOperationStatus.AlreadyBoundToCurrentUser)
                    : new ClaimOperationResult(false, ClaimOperationStatus.AlreadyBoundToAnotherAccount);
            }

            if (order.Status != CommerceOrderStatus.Fulfilled ||
                !PaddleWebhookService.VerifyClaimToken(order.EmailClaimTokenHash, token))
            {
                return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
            }

            var boundCount = await BindOrderCoreAsync(
                order: order,
                userId: user.Id,
                ipAddress: ipAddress,
                auditAction: "ClaimedViaEmailLink",
                auditDetail: $"Order {order.ProviderTransactionId} claimed via signed one-time fulfillment email link.",
                now: now,
                cancellationToken: cancellationToken);

            logger.LogInformation(
                "User {UserId} claimed CommerceOrder #{OrderId} ({TransactionId}) via email claim link ({Count} license(s)).",
                user.Id, order.Id, order.ProviderTransactionId, boundCount);

            return new ClaimOperationResult(true, ClaimOperationStatus.Bound, BoundLicenseCount: boundCount);
        }
        finally
        {
            OrderClaimLock.Release();
        }
    }

    public async Task<ClaimOperationResult> DismissOrderClaimAsync(
        User user,
        int orderId,
        bool includeSandbox,
        CancellationToken cancellationToken = default)
    {
        if (orderId <= 0)
        {
            return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
        }

        var orderExists = await db.CommerceOrders
            .AsNoTracking()
            .AnyAsync(o => o.Id == orderId && (includeSandbox || o.Environment == CommerceEnvironment.Live), cancellationToken);
        if (!orderExists)
        {
            return new ClaimOperationResult(false, ClaimOperationStatus.NotFound);
        }

        var alreadyDismissed = await db.UserDismissedOrderClaims
            .AsNoTracking()
            .AnyAsync(d => d.UserId == user.Id && d.CommerceOrderId == orderId, cancellationToken);
        if (!alreadyDismissed)
        {
            db.UserDismissedOrderClaims.Add(new UserDismissedOrderClaim
            {
                UserId = user.Id,
                CommerceOrderId = orderId,
                DismissedAtUtc = DateTime.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
        }

        return new ClaimOperationResult(true, ClaimOperationStatus.Dismissed);
    }

    private async Task<int> BindOrderCoreAsync(
        CommerceOrder order,
        string userId,
        string ipAddress,
        string auditAction,
        string auditDetail,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var unboundCodes = await db.LicenseCodes
            .Where(c => c.CommerceOrderId == order.Id &&
                        c.Status == LicenseCodeStatus.Issued &&
                        c.OwnerUserId == null)
            .OrderBy(c => c.Id)
            .ToListAsync(cancellationToken);

        foreach (var code in unboundCodes)
        {
            code.OwnerUserId = userId;
            code.BoundAtUtc = now;
            if (!code.SupportStartAtUtc.HasValue)
            {
                code.SupportStartAtUtc = now;
                code.SupportExpiresAtUtc = now.AddYears(1);
            }

            db.LicenseAuditLogs.Add(new LicenseAuditLog
            {
                LicenseCodeId = code.Id,
                Action = auditAction,
                ActorUserId = userId,
                Detail = auditDetail,
                IpAddress = ipAddress,
                CreatedAtUtc = now
            });
        }

        order.UserId = userId;
        order.ClaimTokenHash = null;
        order.EmailClaimTokenHash = null;
        order.UpdatedAtUtc = now;

        var openChallenges = await db.OrderClaimChallenges
            .Where(c => c.CommerceOrderId == order.Id && c.ConsumedAtUtc == null)
            .ToListAsync(cancellationToken);
        foreach (var c in openChallenges)
        {
            c.ConsumedAtUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken);
        return unboundCodes.Count;
    }

    private async Task<Dictionary<int, (int UnboundIssuedCount, int ActiveDeviceCount)>> LoadUnboundLicenseStatsAsync(
        IReadOnlyCollection<int> orderIds,
        CancellationToken cancellationToken)
    {
        if (orderIds.Count == 0)
        {
            return [];
        }

        // Separate range scan avoids MySQL LEFT JOIN full-table scan across 2.1M+ LicenseCodes rows.
        var nullableIds = orderIds.Select(id => (int?)id).ToList();
        var codes = await db.LicenseCodes
            .AsNoTracking()
            .Where(c => nullableIds.Contains(c.CommerceOrderId) &&
                        c.Status == LicenseCodeStatus.Issued &&
                        c.OwnerUserId == null)
            .Select(c => new { c.Id, OrderId = c.CommerceOrderId!.Value })
            .ToListAsync(cancellationToken);

        if (codes.Count == 0)
        {
            return [];
        }

        var codeIds = codes.Select(c => c.Id).ToList();
        var activeCountsByCode = await db.LicenseActivations
            .AsNoTracking()
            .Where(a => codeIds.Contains(a.LicenseCodeId) && a.IsActive)
            .GroupBy(a => a.LicenseCodeId)
            .Select(g => new { LicenseCodeId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.LicenseCodeId, x => x.Count, cancellationToken);

        var result = new Dictionary<int, (int UnboundIssuedCount, int ActiveDeviceCount)>();
        foreach (var group in codes.GroupBy(c => c.OrderId))
        {
            var deviceCount = group.Sum(c => activeCountsByCode.GetValueOrDefault(c.Id));
            result[group.Key] = (group.Count(), deviceCount);
        }

        return result;
    }

    private static bool TryParseEmailClaim(string? raw, out int orderId, out string token)
    {
        orderId = 0;
        token = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        var dotIndex = trimmed.IndexOf('.');
        if (dotIndex <= 0 || dotIndex >= trimmed.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(trimmed[..dotIndex], NumberStyles.None, CultureInfo.InvariantCulture, out orderId) || orderId <= 0)
        {
            return false;
        }

        token = trimmed[(dotIndex + 1)..].Trim();
        return token.Length >= PaddleWebhookService.MinClaimTokenLength && token.Length <= 128;
    }

    private static string? NormalizeOtpCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var digits = new string(raw.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        return digits.Length == 6 && digits.All(char.IsAsciiDigit) ? digits : null;
    }

    private static string ComputeOtpHash(string salt, string otpCode)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{salt}:{otpCode}"));
        return Convert.ToHexStringLower(bytes);
    }

    private static bool FixedTimeEqualsHex(string expectedHex, string actualHex)
    {
        var expectedBytes = Encoding.UTF8.GetBytes(expectedHex.Trim().ToLowerInvariant());
        var actualBytes = Encoding.UTF8.GetBytes(actualHex.Trim().ToLowerInvariant());
        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    private static DateTime EnsureUtc(DateTime dt) =>
        dt.Kind == DateTimeKind.Utc ? dt : DateTime.SpecifyKind(dt, DateTimeKind.Utc);
}
