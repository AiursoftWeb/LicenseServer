using System.Globalization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.LicenseServer.Services.Licensing;

public static class LicenseErrorCodes
{
    public const string PoolNotInitiated = "POOL_NOT_INITIATED";
    public const string InvalidCode = "INVALID_CODE";
    public const string NotIssued = "NOT_ISSUED";
    public const string Revoked = "REVOKED";
    public const string Refunded = "REFUNDED";
    public const string ActiveLimitReached = "ACTIVE_LIMIT_REACHED";
    public const string LifetimeLimitReached = "LIFETIME_LIMIT_REACHED";
    public const string InvalidRequest = "INVALID_REQUEST";
    public const string PreviewEnded = "PREVIEW_ENDED";
    public const string PreviewAlreadyUsed = "PREVIEW_ALREADY_USED";
}

public record LicensePrecheckResult(
    bool Valid,
    bool Eligible,
    string? ErrorCode,
    string Message,
    int ActiveDevices = 0,
    int MaxActiveDevices = 7,
    bool AlreadyActivated = false,
    int? LicenseId = null,
    string? LicenseCodeSuffix = null,
    bool IsPreview = false,
    DateTime? ExpiresAtUtc = null);

public record LicenseActivateResult(
    bool Success,
    string? ErrorCode,
    string Message,
    int ActiveDevices = 0,
    int MaxActiveDevices = 7,
    int? LicenseId = null,
    string? LicenseCodeSuffix = null,
    SignedLicenseEnvelope? Envelope = null,
    bool IsPreview = false,
    DateTime? ExpiresAtUtc = null);

public enum LicenseRedeemStatus
{
    Redeemed = 0,
    AlreadyBoundToCurrentUser = 1,
    InvalidFormat = 2,
    PreviewCodeNotRedeemable = 3,
    NotFound = 4,
    NotIssued = 5,
    Revoked = 6,
    Refunded = 7,
    AlreadyBoundToAnotherAccount = 8
}

public record LicenseRedeemResult(
    bool Success,
    LicenseRedeemStatus Status);

public enum LicenseOwnerUpdateStatus
{
    Updated = 0,
    Unbound = 1,
    LicenseNotFound = 2,
    LicenseNotIssued = 3,
    UserNotFound = 4,
    AlreadyUnbound = 5,
    AlreadyBoundToTargetUser = 6
}

public record LicenseOwnerUpdateResult(
    bool Success,
    LicenseOwnerUpdateStatus Status,
    string? TargetUserLabel = null);

public enum LicenseControlUpdateStatus
{
    Updated = 0,
    LicenseNotFound = 1,
    CannotReturnToStock = 2
}

public enum LicenseReplaceStatus
{
    Replaced = 0,
    LicenseNotFound = 1,
    NotEligibleForReplacement = 2,
    PoolNotInitiated = 3,
    OutOfStock = 4
}

public record LicenseReplaceResult(
    bool Success,
    LicenseReplaceStatus Status,
    LicenseCode? ReplacementLicense = null);

public record LicenseVerifyResult(
    bool Valid,
    string Message,
    SignedLicensePayload? Payload = null,
    LicenseCodeStatus? CurrentStatus = null,
    int? ActiveDevices = null,
    int? MaxActiveDevices = null);

public record AccountSupportSummary(
    bool HasActiveSupport,
    DateTime? SupportExpiresAtUtc,
    int ActiveLicenseCount);

public class LicenseManagementService(
    TemplateDbContext db,
    LicensePoolService poolService,
    LicenseHashIndexService hashIndex,
    LicenseSigningService signingService,
    IOptions<LicensePoolOptions> poolOptions,
    ILogger<LicenseManagementService> logger) : IScopedDependency
{
    private static readonly SemaphoreSlim IssueLock = new(1, 1);
    private static readonly SemaphoreSlim PreviewLock = new(1, 1);

    // SECURITY & FINANCIAL INVARIANT (MR !76 / !77):
    // Per-code striped lock pool serializing both paid device activations (ActivateAsync) and account
    // redemptions (RedeemCodeAsync) on the same activation code. Without this lock:
    //   1. Parallel /api/pro/activate calls with distinct hardware fingerprints race past MaxActiveDevices (7)
    //      and mint extra permanent Ed25519-signed offline licenses on a single $29 key.
    //   2. Parallel /MyLicenses/Redeem calls from two users on an unbound key both pass OwnerUserId == null,
    //      both return Success, and corrupt LicenseAuditLogs with conflicting ownership claims.
    private const int CodeLockStripes = 64;
    private static readonly SemaphoreSlim[] CodeLocks = Enumerable
        .Range(0, CodeLockStripes)
        .Select(_ => new SemaphoreSlim(1, 1))
        .ToArray();

    private static SemaphoreSlim GetCodeLock(string normalizedCode)
    {
        var hash = unchecked((uint)normalizedCode.GetHashCode(StringComparison.Ordinal));
        return CodeLocks[hash % CodeLockStripes];
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    private bool IsConfiguredPreviewCode(string normalizedCode)
    {
        var configured = poolOptions.Value.PreviewActivationCode;
        return LicenseCodeFormatter.TryNormalize(configured, out var normalizedPreview) &&
               string.Equals(normalizedCode, normalizedPreview, StringComparison.Ordinal);
    }

    public async Task<LicenseCode> IssueNextCodeAsync(
        LicenseIssueChannel channel,
        string? issuedByUserId,
        string? ownerUserId = null,
        string? recipientNote = null,
        string? externalOrderId = null,
        string? issueReason = null,
        int? maxActiveDevices = null,
        int? maxLifetimeDevices = null,
        string? ipAddress = null,
        int? commerceOrderId = null,
        CancellationToken cancellationToken = default)
    {
        var state = await poolService.EnsurePoolInitializedAsync(cancellationToken);
        if (!state.Initiated)
        {
            throw new InvalidOperationException("License pool is not initiated yet.");
        }

        await IssueLock.WaitAsync(cancellationToken);
        try
        {
            var nextCode = await db.LicenseCodes
                .OrderBy(c => c.Id)
                .FirstOrDefaultAsync(
                    c => c.Status == LicenseCodeStatus.InStock &&
                         c.OwnerUserId == null &&
                         c.IssuedAtUtc == null,
                    cancellationToken)
                ?? throw new InvalidOperationException("No available activation codes left in stock.");

            var now = DateTime.UtcNow;
            nextCode.Status = LicenseCodeStatus.Issued;
            nextCode.Channel = channel == LicenseIssueChannel.None ? LicenseIssueChannel.Internal : channel;
            nextCode.IssuedAtUtc = now;
            nextCode.IssuedByUserId = issuedByUserId;
            nextCode.RecipientNote = string.IsNullOrWhiteSpace(recipientNote) ? null : recipientNote.Trim();
            nextCode.ExternalOrderId = string.IsNullOrWhiteSpace(externalOrderId) ? null : externalOrderId.Trim();
            nextCode.CommerceOrderId = commerceOrderId;
            nextCode.IssueReason = string.IsNullOrWhiteSpace(issueReason) ? null : issueReason.Trim();

            // FINANCIAL INVARIANT (MR !77): Enforce the same [1..1000] / [MaxActive..10000] bounds as
            // UpdateLicenseControlAsync so a manually issued code can never have MaxLifetimeDevices < MaxActiveDevices
            // or unbounded device limits.
            if (maxActiveDevices is > 0)
            {
                nextCode.MaxActiveDevices = Math.Clamp(maxActiveDevices.Value, 1, 1000);
            }

            if (maxLifetimeDevices is > 0)
            {
                nextCode.MaxLifetimeDevices = Math.Clamp(maxLifetimeDevices.Value, nextCode.MaxActiveDevices, 10000);
            }
            else if (nextCode.MaxLifetimeDevices < nextCode.MaxActiveDevices)
            {
                nextCode.MaxLifetimeDevices = nextCode.MaxActiveDevices;
            }

            if (!string.IsNullOrWhiteSpace(ownerUserId))
            {
                nextCode.OwnerUserId = ownerUserId;
                nextCode.BoundAtUtc = now;
            }

            // Direct website / Paddle sales start 1-year official support on issuance.
            // External channels (Taobao/Amazon) & Gifts start on first bind or first online activation.
            if (nextCode.Channel is LicenseIssueChannel.Website or LicenseIssueChannel.Paddle ||
                nextCode.BoundAtUtc.HasValue)
            {
                nextCode.SupportStartAtUtc = now;
                nextCode.SupportExpiresAtUtc = now.AddYears(1);
            }

            db.LicenseAuditLogs.Add(new LicenseAuditLog
            {
                LicenseCodeId = nextCode.Id,
                Action = "Issued",
                ActorUserId = issuedByUserId,
                Detail = $"Issued via {nextCode.Channel}. Order={nextCode.ExternalOrderId ?? "-"}, Recipient={nextCode.RecipientNote ?? "-"}, Reason={nextCode.IssueReason ?? "-"}",
                IpAddress = ipAddress,
                CreatedAtUtc = now
            });

            await db.SaveChangesAsync(cancellationToken);
            return nextCode;
        }
        finally
        {
            IssueLock.Release();
        }
    }

    public async Task<LicensePrecheckResult> PrecheckAsync(
        string? rawCode,
        string? hardwareFingerprintHash,
        CancellationToken cancellationToken = default)
    {
        var state = await poolService.GetPoolStateAsync(cancellationToken);
        if (state is not { Initiated: true })
        {
            return new LicensePrecheckResult(false, false, LicenseErrorCodes.PoolNotInitiated,
                "License pool is still initializing. Please try again shortly.");
        }

        if (!LicenseCodeFormatter.TryNormalize(rawCode, out var normalized))
        {
            return new LicensePrecheckResult(false, false, LicenseErrorCodes.InvalidCode,
                "The activation code format is invalid.");
        }

        if (IsConfiguredPreviewCode(normalized))
        {
            return await PrecheckPreviewAsync(normalized, hardwareFingerprintHash, cancellationToken);
        }

        if (hashIndex.IsLoaded && !hashIndex.ContainsCode(normalized))
        {
            return new LicensePrecheckResult(false, false, LicenseErrorCodes.InvalidCode,
                "The activation code was not found.");
        }

        var license = await db.LicenseCodes
            .AsNoTracking()
            .Include(c => c.Activations)
            .FirstOrDefaultAsync(c => c.Code == normalized, cancellationToken);

        if (license == null)
        {
            return new LicensePrecheckResult(false, false, LicenseErrorCodes.InvalidCode,
                "The activation code was not found.");
        }

        var activeCount = license.Activations.Count(a => a.IsActive);
        var lifetimeCount = license.Activations.Count;
        var suffix = LicenseCodeFormatter.GetSuffix(license.Code);

        switch (license.Status)
        {
            case LicenseCodeStatus.InStock:
                return new LicensePrecheckResult(true, false, LicenseErrorCodes.NotIssued,
                    "This activation code has not been issued yet.",
                    activeCount, license.MaxActiveDevices, false, license.Id, suffix);
            case LicenseCodeStatus.Revoked:
                return new LicensePrecheckResult(true, false, LicenseErrorCodes.Revoked,
                    "This activation code has been revoked.",
                    activeCount, license.MaxActiveDevices, false, license.Id, suffix);
            case LicenseCodeStatus.Refunded:
                return new LicensePrecheckResult(true, false, LicenseErrorCodes.Refunded,
                    "This activation code has been refunded and is no longer valid.",
                    activeCount, license.MaxActiveDevices, false, license.Id, suffix);
        }

        var normalizedFp = hardwareFingerprintHash?.Trim();
        var existing = string.IsNullOrWhiteSpace(normalizedFp)
            ? null
            : license.Activations.FirstOrDefault(a =>
                string.Equals(a.HardwareFingerprintHash, normalizedFp, StringComparison.OrdinalIgnoreCase));

        if (existing is { IsActive: true })
        {
            return new LicensePrecheckResult(true, true, null,
                "This device is already activated on this license.",
                activeCount, license.MaxActiveDevices, true, license.Id, suffix);
        }

        if (activeCount >= license.MaxActiveDevices)
        {
            return new LicensePrecheckResult(true, false, LicenseErrorCodes.ActiveLimitReached,
                $"Active device limit reached ({activeCount}/{license.MaxActiveDevices}). Please remove an old device in your account portal and retry.",
                activeCount, license.MaxActiveDevices, false, license.Id, suffix);
        }

        if (existing == null && lifetimeCount >= license.MaxLifetimeDevices)
        {
            return new LicensePrecheckResult(true, false, LicenseErrorCodes.LifetimeLimitReached,
                "This activation code has reached its lifetime hardware activation limit. Please contact leadership@aiursoft.com.",
                activeCount, license.MaxActiveDevices, false, license.Id, suffix);
        }

        return new LicensePrecheckResult(true, true, null,
            "Activation code is valid and eligible for activation.",
            activeCount, license.MaxActiveDevices, false, license.Id, suffix);
    }

    public async Task<LicenseActivateResult> ActivateAsync(
        string? rawCode,
        string? hardwareFingerprintHash,
        string? boardModelHash,
        string? motherboardModel,
        string? hostname,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        var state = await poolService.GetPoolStateAsync(cancellationToken);
        if (state is not { Initiated: true })
        {
            return new LicenseActivateResult(false, LicenseErrorCodes.PoolNotInitiated,
                "License pool is still initializing. Please try again shortly.");
        }

        if (!LicenseCodeFormatter.TryNormalize(rawCode, out var normalized))
        {
            return new LicenseActivateResult(false, LicenseErrorCodes.InvalidCode,
                "The activation code format is invalid.");
        }

        if (string.IsNullOrWhiteSpace(hardwareFingerprintHash) || string.IsNullOrWhiteSpace(boardModelHash))
        {
            return new LicenseActivateResult(false, LicenseErrorCodes.InvalidRequest,
                "Both hw_fingerprint_hash and board_model_hash are required.");
        }

        if (hardwareFingerprintHash.Trim().Length > 128 || boardModelHash.Trim().Length > 128)
        {
            return new LicenseActivateResult(false, LicenseErrorCodes.InvalidRequest,
                "hw_fingerprint_hash and board_model_hash must each be at most 128 characters.");
        }

        if (IsConfiguredPreviewCode(normalized))
        {
            return await ActivatePreviewAsync(
                state,
                normalized,
                hardwareFingerprintHash,
                boardModelHash,
                motherboardModel,
                hostname,
                ipAddress,
                cancellationToken);
        }

        if (hashIndex.IsLoaded && !hashIndex.ContainsCode(normalized))
        {
            return new LicenseActivateResult(false, LicenseErrorCodes.InvalidCode,
                "The activation code was not found.");
        }

        var fp = hardwareFingerprintHash.Trim();
        var bmHash = boardModelHash.Trim();
        var boardModel = Truncate(string.IsNullOrWhiteSpace(motherboardModel) ? "Unknown" : motherboardModel.Trim(), 256);
        var host = Truncate(string.IsNullOrWhiteSpace(hostname) ? "Unknown" : hostname.Trim(), 256);
        var clientIp = Truncate(string.IsNullOrWhiteSpace(ipAddress) ? "unknown" : ipAddress.Trim(), 64);

        DateTime now;
        string productEdition;
        int licenseId;
        int activeCount;
        int maxActiveDevices;
        string suffix;

        // Serialize concurrent activations on the same license code so parallel requests
        // cannot race past MaxActiveDevices or MaxLifetimeDevices and mint extra signed keys.
        var activationLock = GetCodeLock(normalized);
        await activationLock.WaitAsync(cancellationToken);
        try
        {
            var license = await db.LicenseCodes
                .Include(c => c.Activations)
                .FirstOrDefaultAsync(c => c.Code == normalized, cancellationToken);

            if (license == null)
            {
                return new LicenseActivateResult(false, LicenseErrorCodes.InvalidCode,
                    "The activation code was not found.");
            }

            activeCount = license.Activations.Count(a => a.IsActive);
            var lifetimeCount = license.Activations.Count;
            suffix = LicenseCodeFormatter.GetSuffix(license.Code);

            switch (license.Status)
            {
                case LicenseCodeStatus.InStock:
                    return new LicenseActivateResult(false, LicenseErrorCodes.NotIssued,
                        "This activation code has not been issued yet.",
                        activeCount, license.MaxActiveDevices, license.Id, suffix);
                case LicenseCodeStatus.Revoked:
                    return new LicenseActivateResult(false, LicenseErrorCodes.Revoked,
                        "This activation code has been revoked.",
                        activeCount, license.MaxActiveDevices, license.Id, suffix);
                case LicenseCodeStatus.Refunded:
                    return new LicenseActivateResult(false, LicenseErrorCodes.Refunded,
                        "This activation code has been refunded and is no longer valid.",
                        activeCount, license.MaxActiveDevices, license.Id, suffix);
            }

            now = DateTime.UtcNow;

            var existing = license.Activations.FirstOrDefault(a =>
                string.Equals(a.HardwareFingerprintHash, fp, StringComparison.OrdinalIgnoreCase));

            if (existing is { IsActive: true })
            {
                existing.BoardModelHash = bmHash;
                existing.MotherboardModel = boardModel;
                existing.Hostname = host;
                existing.LastIpAddress = clientIp;
                existing.LastActivatedAtUtc = now;
            }
            else
            {
                if (activeCount >= license.MaxActiveDevices)
                {
                    return new LicenseActivateResult(false, LicenseErrorCodes.ActiveLimitReached,
                        $"Active device limit reached ({activeCount}/{license.MaxActiveDevices}). Please remove an old device in your account portal and retry.",
                        activeCount, license.MaxActiveDevices, license.Id, suffix);
                }

                if (existing != null)
                {
                    // Previously removed device re-activating: re-occupies 1 active slot without double-counting lifetime cap.
                    existing.IsActive = true;
                    existing.DeletedAtUtc = null;
                    existing.BoardModelHash = bmHash;
                    existing.MotherboardModel = boardModel;
                    existing.Hostname = host;
                    existing.LastIpAddress = clientIp;
                    existing.LastActivatedAtUtc = now;
                    activeCount++;
                }
                else
                {
                    if (lifetimeCount >= license.MaxLifetimeDevices)
                    {
                        return new LicenseActivateResult(false, LicenseErrorCodes.LifetimeLimitReached,
                            "This activation code has reached its lifetime hardware activation limit. Please contact leadership@aiursoft.com.",
                            activeCount, license.MaxActiveDevices, license.Id, suffix);
                    }

                    db.LicenseActivations.Add(new LicenseActivation
                    {
                        LicenseCodeId = license.Id,
                        HardwareFingerprintHash = fp,
                        BoardModelHash = bmHash,
                        MotherboardModel = boardModel,
                        Hostname = host,
                        LastIpAddress = clientIp,
                        IsActive = true,
                        FirstActivatedAtUtc = now,
                        LastActivatedAtUtc = now
                    });
                    activeCount++;
                }
            }

            license.FirstActivatedAtUtc ??= now;
            if (!license.SupportStartAtUtc.HasValue)
            {
                license.SupportStartAtUtc = now;
                license.SupportExpiresAtUtc = now.AddYears(1);
            }

            db.LicenseAuditLogs.Add(new LicenseAuditLog
            {
                LicenseCodeId = license.Id,
                Action = "Activated",
                Detail = $"Activated device host={host}, board={boardModel}, fp={fp[..Math.Min(8, fp.Length)]}...",
                IpAddress = clientIp,
                CreatedAtUtc = now
            });

            await db.SaveChangesAsync(cancellationToken);

            productEdition = license.ProductEdition;
            licenseId = license.Id;
            maxActiveDevices = license.MaxActiveDevices;
        }
        finally
        {
            activationLock.Release();
        }

        var standardDurationYears = Math.Max(1, poolOptions.Value.StandardDurationYears);
        var expiresAtUtc = EnsureUtc(now.AddYears(standardDurationYears));
        var payload = new SignedLicensePayload(
            SchemaVersion: 1,
            KeyId: state.SigningKeyId,
            ProductEdition: productEdition,
            LicenseId: licenseId,
            LicenseCodeSuffix: suffix,
            BoardModelHash: bmHash,
            HwFingerprintHash: fp,
            ActivatedAt: now.ToString("O", CultureInfo.InvariantCulture),
            ExpiresAt: expiresAtUtc.ToString("O", CultureInfo.InvariantCulture),
            LicenseType: "standard");

        var envelope = signingService.SignLicensePayload(payload, state.SigningPrivateKeyProtected);
        return new LicenseActivateResult(
            Success: true,
            ErrorCode: null,
            Message: "Device activated successfully.",
            ActiveDevices: activeCount,
            MaxActiveDevices: maxActiveDevices,
            LicenseId: licenseId,
            LicenseCodeSuffix: suffix,
            Envelope: envelope,
            IsPreview: false,
            ExpiresAtUtc: expiresAtUtc);
    }

    private async Task<LicensePrecheckResult> PrecheckPreviewAsync(
        string normalizedPreviewCode,
        string? hardwareFingerprintHash,
        CancellationToken cancellationToken)
    {
        var opts = poolOptions.Value;
        var suffix = LicenseCodeFormatter.GetSuffix(normalizedPreviewCode);
        if (!opts.AllowPreviewActivationCode)
        {
            return new LicensePrecheckResult(
                Valid: false,
                Eligible: false,
                ErrorCode: LicenseErrorCodes.PreviewEnded,
                Message: "The AnduinOS 2 Pro Public Preview has ended. Get a permanent AnduinOS 2 Pro license at https://www.anduinos.com/pro.",
                ActiveDevices: 0,
                MaxActiveDevices: 1,
                AlreadyActivated: false,
                LicenseId: null,
                LicenseCodeSuffix: suffix,
                IsPreview: true);
        }

        var durationDays = Math.Max(1, opts.PreviewDurationDays);
        var normalizedFp = hardwareFingerprintHash?.Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(normalizedFp))
        {
            var existing = await db.PreviewActivations
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.HardwareFingerprintHash == normalizedFp, cancellationToken);

            if (existing != null)
            {
                var existingExpiresAtUtc = EnsureUtc(existing.ExpiresAtUtc);
                if (existingExpiresAtUtc <= DateTime.UtcNow)
                {
                    return new LicensePrecheckResult(
                        Valid: true,
                        Eligible: false,
                        ErrorCode: LicenseErrorCodes.PreviewAlreadyUsed,
                        Message: $"This device has already completed its {durationDays}-day AnduinOS 2 Pro Public Preview. Get a permanent AnduinOS 2 Pro license at https://www.anduinos.com/pro.",
                        ActiveDevices: 1,
                        MaxActiveDevices: 1,
                        AlreadyActivated: false,
                        LicenseId: existing.Id,
                        LicenseCodeSuffix: suffix,
                        IsPreview: true,
                        ExpiresAtUtc: existingExpiresAtUtc);
                }

                return new LicensePrecheckResult(
                    Valid: true,
                    Eligible: true,
                    ErrorCode: null,
                    Message: $"AnduinOS 2 Pro (Preview) is active on this device until {existingExpiresAtUtc:yyyy-MM-dd} UTC. Official support tickets are not included during preview.",
                    ActiveDevices: 1,
                    MaxActiveDevices: 1,
                    AlreadyActivated: true,
                    LicenseId: existing.Id,
                    LicenseCodeSuffix: suffix,
                    IsPreview: true,
                    ExpiresAtUtc: existingExpiresAtUtc);
            }
        }

        return new LicensePrecheckResult(
            Valid: true,
            Eligible: true,
            ErrorCode: null,
            Message: $"AnduinOS 2 Pro (Preview) — {durationDays}-day free preview, no official support tickets included. Everything you install stays yours after preview ends.",
            ActiveDevices: 0,
            MaxActiveDevices: 1,
            AlreadyActivated: false,
            LicenseId: null,
            LicenseCodeSuffix: suffix,
            IsPreview: true);
    }

    private async Task<LicenseActivateResult> ActivatePreviewAsync(
        LicensePoolState state,
        string normalizedPreviewCode,
        string hardwareFingerprintHash,
        string boardModelHash,
        string? motherboardModel,
        string? hostname,
        string ipAddress,
        CancellationToken cancellationToken)
    {
        var opts = poolOptions.Value;
        var suffix = LicenseCodeFormatter.GetSuffix(normalizedPreviewCode);
        if (!opts.AllowPreviewActivationCode)
        {
            return new LicenseActivateResult(
                Success: false,
                ErrorCode: LicenseErrorCodes.PreviewEnded,
                Message: "The AnduinOS 2 Pro Public Preview has ended. Get a permanent AnduinOS 2 Pro license at https://www.anduinos.com/pro.",
                ActiveDevices: 0,
                MaxActiveDevices: 1,
                LicenseId: null,
                LicenseCodeSuffix: suffix,
                IsPreview: true);
        }

        var durationDays = Math.Max(1, opts.PreviewDurationDays);
        var fpRaw = hardwareFingerprintHash.Trim();
        var fpKey = fpRaw.ToLowerInvariant();
        var bmHash = boardModelHash.Trim();
        var boardModel = Truncate(string.IsNullOrWhiteSpace(motherboardModel) ? "Unknown" : motherboardModel.Trim(), 256);
        var host = Truncate(string.IsNullOrWhiteSpace(hostname) ? "Unknown" : hostname.Trim(), 256);
        var clientIp = Truncate(string.IsNullOrWhiteSpace(ipAddress) ? "unknown" : ipAddress.Trim(), 64);
        var now = DateTime.UtcNow;

        PreviewActivation record;
        await PreviewLock.WaitAsync(cancellationToken);
        try
        {
            var existing = await db.PreviewActivations
                .FirstOrDefaultAsync(p => p.HardwareFingerprintHash == fpKey, cancellationToken);

            if (existing != null)
            {
                var existingExpiresAtUtc = EnsureUtc(existing.ExpiresAtUtc);
                if (existingExpiresAtUtc <= now)
                {
                    return new LicenseActivateResult(
                        Success: false,
                        ErrorCode: LicenseErrorCodes.PreviewAlreadyUsed,
                        Message: $"This device has already completed its {durationDays}-day AnduinOS 2 Pro Public Preview. Get a permanent AnduinOS 2 Pro license at https://www.anduinos.com/pro.",
                        ActiveDevices: 1,
                        MaxActiveDevices: 1,
                        LicenseId: existing.Id,
                        LicenseCodeSuffix: suffix,
                        IsPreview: true,
                        ExpiresAtUtc: existingExpiresAtUtc);
                }

                existing.BoardModelHash = bmHash;
                existing.MotherboardModel = boardModel;
                existing.Hostname = host;
                existing.LastIpAddress = clientIp;
                existing.LastActivatedAtUtc = now;
                existing.ActivationCount++;
                record = existing;
            }
            else
            {
                record = new PreviewActivation
                {
                    HardwareFingerprintHash = fpKey,
                    BoardModelHash = bmHash,
                    MotherboardModel = boardModel,
                    Hostname = host,
                    LastIpAddress = clientIp,
                    ActivationCount = 1,
                    FirstActivatedAtUtc = now,
                    LastActivatedAtUtc = now,
                    ExpiresAtUtc = now.AddDays(durationDays)
                };
                db.PreviewActivations.Add(record);
            }

            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            PreviewLock.Release();
        }

        var recordExpiresAtUtc = EnsureUtc(record.ExpiresAtUtc);
        logger.LogInformation(
            "Issued AnduinOS 2 Pro Preview license id={PreviewId} host={Hostname} board={BoardModel} expires={ExpiresAtUtc:O} count={ActivationCount}",
            record.Id,
            host,
            boardModel,
            recordExpiresAtUtc,
            record.ActivationCount);

        var payload = new SignedLicensePayload(
            SchemaVersion: 2,
            KeyId: state.SigningKeyId,
            ProductEdition: opts.ProductEdition,
            LicenseId: record.Id,
            LicenseCodeSuffix: suffix,
            BoardModelHash: bmHash,
            HwFingerprintHash: fpRaw,
            ActivatedAt: now.ToString("O", CultureInfo.InvariantCulture),
            ExpiresAt: recordExpiresAtUtc.ToString("O", CultureInfo.InvariantCulture),
            LicenseType: "preview");

        var envelope = signingService.SignLicensePayload(payload, state.SigningPrivateKeyProtected);
        return new LicenseActivateResult(
            Success: true,
            ErrorCode: null,
            Message: $"AnduinOS 2 Pro (Preview) activated until {recordExpiresAtUtc:yyyy-MM-dd} UTC. Official support tickets are not included during preview.",
            ActiveDevices: 1,
            MaxActiveDevices: 1,
            LicenseId: record.Id,
            LicenseCodeSuffix: suffix,
            Envelope: envelope,
            IsPreview: true,
            ExpiresAtUtc: recordExpiresAtUtc);
    }

    public async Task<LicenseVerifyResult> VerifyEnvelopeAsync(
        string? payloadBase64,
        string? signatureBase64,
        CancellationToken cancellationToken = default)
    {
        var state = await poolService.GetPoolStateAsync(cancellationToken);
        if (state is not { Initiated: true })
        {
            return new LicenseVerifyResult(false, "License pool is not initiated.");
        }

        if (string.IsNullOrWhiteSpace(payloadBase64) || string.IsNullOrWhiteSpace(signatureBase64))
        {
            return new LicenseVerifyResult(false, "Both payload and signature are required.");
        }

        var (isValid, payload) = signingService.VerifyLicenseEnvelope(
            payloadBase64.Trim(),
            signatureBase64.Trim(),
            state.SigningPublicKeyBase64);

        if (!isValid || payload == null)
        {
            return new LicenseVerifyResult(false, "Invalid Ed25519 signature or malformed payload.");
        }

        if (payload.SchemaVersion == 2 ||
            string.Equals(payload.LicenseType, "preview", StringComparison.OrdinalIgnoreCase))
        {
            var preview = await db.PreviewActivations
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == payload.LicenseId, cancellationToken);

            var expired = DateTime.TryParse(
                              payload.ExpiresAt,
                              CultureInfo.InvariantCulture,
                              DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                              out var expiresAt) &&
                          expiresAt <= DateTime.UtcNow;

            return new LicenseVerifyResult(
                Valid: true,
                Message: expired
                    ? "Ed25519 signature verified (Preview license has expired)."
                    : "Ed25519 signature verified successfully (Preview license).",
                Payload: payload,
                CurrentStatus: null,
                ActiveDevices: preview != null ? 1 : null,
                MaxActiveDevices: preview != null ? 1 : null);
        }

        var license = await db.LicenseCodes
            .AsNoTracking()
            .Include(c => c.Activations)
            .FirstOrDefaultAsync(c => c.Id == payload.LicenseId, cancellationToken);

        return new LicenseVerifyResult(
            Valid: true,
            Message: "Ed25519 signature verified successfully.",
            Payload: payload,
            CurrentStatus: license?.Status,
            ActiveDevices: license?.Activations.Count(a => a.IsActive),
            MaxActiveDevices: license?.MaxActiveDevices);
    }

    public async Task<LicenseRedeemResult> RedeemCodeAsync(
        string? rawCode,
        string userId,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        if (!LicenseCodeFormatter.TryNormalize(rawCode, out var normalized))
        {
            return new LicenseRedeemResult(false, LicenseRedeemStatus.InvalidFormat);
        }

        if (IsConfiguredPreviewCode(normalized))
        {
            return new LicenseRedeemResult(false, LicenseRedeemStatus.PreviewCodeNotRedeemable);
        }

        if (hashIndex.IsLoaded && !hashIndex.ContainsCode(normalized))
        {
            return new LicenseRedeemResult(false, LicenseRedeemStatus.NotFound);
        }

        // SECURITY INVARIANT (MR !77): Serialize concurrent redemptions on the same code so two
        // users racing to redeem an unbound key can never both succeed or double-write audit logs.
        var redeemLock = GetCodeLock(normalized);
        await redeemLock.WaitAsync(cancellationToken);
        try
        {
            var license = await db.LicenseCodes
                .FirstOrDefaultAsync(c => c.Code == normalized, cancellationToken);

            if (license == null)
            {
                return new LicenseRedeemResult(false, LicenseRedeemStatus.NotFound);
            }

            if (license.Status != LicenseCodeStatus.Issued)
            {
                var redeemStatus = license.Status switch
                {
                    LicenseCodeStatus.InStock => LicenseRedeemStatus.NotIssued,
                    LicenseCodeStatus.Refunded => LicenseRedeemStatus.Refunded,
                    _ => LicenseRedeemStatus.Revoked
                };
                return new LicenseRedeemResult(false, redeemStatus);
            }

            if (license.OwnerUserId != null)
            {
                if (license.OwnerUserId == userId)
                {
                    return new LicenseRedeemResult(true, LicenseRedeemStatus.AlreadyBoundToCurrentUser);
                }

                return new LicenseRedeemResult(false, LicenseRedeemStatus.AlreadyBoundToAnotherAccount);
            }

            var now = DateTime.UtcNow;
            license.OwnerUserId = userId;
            license.BoundAtUtc = now;
            if (!license.SupportStartAtUtc.HasValue)
            {
                license.SupportStartAtUtc = now;
                license.SupportExpiresAtUtc = now.AddYears(1);
            }

            db.LicenseAuditLogs.Add(new LicenseAuditLog
            {
                LicenseCodeId = license.Id,
                Action = "Redeemed",
                ActorUserId = userId,
                Detail = "Activation code bound to user account.",
                IpAddress = ipAddress,
                CreatedAtUtc = now
            });

            if (license.CommerceOrderId.HasValue)
            {
                var order = await db.CommerceOrders
                    .FirstOrDefaultAsync(o => o.Id == license.CommerceOrderId.Value, cancellationToken);
                if (order != null && string.IsNullOrWhiteSpace(order.UserId))
                {
                    var hasOtherUnboundOrOtherOwner = await db.LicenseCodes
                        .AnyAsync(
                            c => c.CommerceOrderId == order.Id &&
                                 c.Id != license.Id &&
                                 c.Status == LicenseCodeStatus.Issued &&
                                 c.OwnerUserId != userId,
                            cancellationToken);
                    if (!hasOtherUnboundOrOtherOwner)
                    {
                        order.UserId = userId;
                        order.ClaimTokenHash = null;
                        order.EmailClaimTokenHash = null;
                        order.UpdatedAtUtc = now;
                    }
                }
            }

            await db.SaveChangesAsync(cancellationToken);
            return new LicenseRedeemResult(true, LicenseRedeemStatus.Redeemed);
        }
        finally
        {
            redeemLock.Release();
        }
    }

    public async Task<bool> RemoveDeviceAsync(
        int licenseId,
        int activationId,
        string actorUserId,
        bool allowAnyOwner,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        var activation = await db.LicenseActivations
            .Include(a => a.LicenseCode)
            .FirstOrDefaultAsync(a => a.Id == activationId && a.LicenseCodeId == licenseId, cancellationToken);

        if (activation == null)
        {
            return false;
        }

        if (!allowAnyOwner &&
            (activation.LicenseCode.OwnerUserId != actorUserId ||
             activation.LicenseCode.Status != LicenseCodeStatus.Issued))
        {
            return false;
        }

        if (!activation.IsActive)
        {
            return true;
        }

        var now = DateTime.UtcNow;
        activation.IsActive = false;
        activation.DeletedAtUtc = now;

        db.LicenseAuditLogs.Add(new LicenseAuditLog
        {
            LicenseCodeId = licenseId,
            Action = "DeviceRemoved",
            ActorUserId = actorUserId,
            Detail = $"Removed device #{activationId} ({activation.Hostname} / {activation.MotherboardModel}).",
            IpAddress = ipAddress,
            CreatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> RenameDeviceAsync(
        int licenseId,
        int activationId,
        string? nickname,
        string actorUserId,
        bool allowAnyOwner,
        CancellationToken cancellationToken = default)
    {
        var activation = await db.LicenseActivations
            .Include(a => a.LicenseCode)
            .FirstOrDefaultAsync(a => a.Id == activationId && a.LicenseCodeId == licenseId, cancellationToken);

        if (activation == null)
        {
            return false;
        }

        if (!allowAnyOwner &&
            (activation.LicenseCode.OwnerUserId != actorUserId ||
             activation.LicenseCode.Status != LicenseCodeStatus.Issued))
        {
            return false;
        }

        activation.Nickname = string.IsNullOrWhiteSpace(nickname) ? null : nickname.Trim();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<LicenseControlUpdateStatus> UpdateLicenseControlAsync(
        int licenseId,
        LicenseCodeStatus status,
        int maxActiveDevices,
        int maxLifetimeDevices,
        string? reason,
        string actorUserId,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        var license = await db.LicenseCodes.FirstOrDefaultAsync(c => c.Id == licenseId, cancellationToken);
        if (license == null)
        {
            return LicenseControlUpdateStatus.LicenseNotFound;
        }

        // FINANCIAL & LIFECYCLE INVARIANT (MR !75): Once a license code has ever left InStock, it must NEVER
        // be returned to InStock. Recycled keys leak prior activation/owner history to the next buyer and break
        // stock allocation invariants (Status == InStock && OwnerUserId == null && IssuedAtUtc == null).
        if (license.Status != LicenseCodeStatus.InStock && status == LicenseCodeStatus.InStock)
        {
            return LicenseControlUpdateStatus.CannotReturnToStock;
        }

        var oldStatus = license.Status;
        var oldMaxActive = license.MaxActiveDevices;
        var oldMaxLifetime = license.MaxLifetimeDevices;

        license.Status = status;
        license.MaxActiveDevices = Math.Clamp(maxActiveDevices, 1, 1000);
        license.MaxLifetimeDevices = Math.Clamp(maxLifetimeDevices, license.MaxActiveDevices, 10000);

        var now = DateTime.UtcNow;
        if (status is LicenseCodeStatus.Revoked or LicenseCodeStatus.Refunded)
        {
            license.RevokedAtUtc ??= now;
            if (!string.IsNullOrWhiteSpace(reason))
            {
                license.RevokedReason = reason.Trim();
            }
        }
        else if (status == LicenseCodeStatus.Issued)
        {
            license.RevokedAtUtc = null;
            license.RevokedReason = null;
        }

        db.LicenseAuditLogs.Add(new LicenseAuditLog
        {
            LicenseCodeId = licenseId,
            Action = "ControlUpdated",
            ActorUserId = actorUserId,
            Detail = $"Status: {oldStatus}->{license.Status}, MaxActive: {oldMaxActive}->{license.MaxActiveDevices}, MaxLifetime: {oldMaxLifetime}->{license.MaxLifetimeDevices}, Reason: {reason ?? "-"}",
            IpAddress = ipAddress,
            CreatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);
        return LicenseControlUpdateStatus.Updated;
    }

    public async Task<int> ResetAllDevicesAsync(
        int licenseId,
        string actorUserId,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        var activeDevices = await db.LicenseActivations
            .Where(a => a.LicenseCodeId == licenseId && a.IsActive)
            .ToListAsync(cancellationToken);

        var now = DateTime.UtcNow;
        foreach (var device in activeDevices)
        {
            device.IsActive = false;
            device.DeletedAtUtc = now;
        }

        db.LicenseAuditLogs.Add(new LicenseAuditLog
        {
            LicenseCodeId = licenseId,
            Action = "DevicesReset",
            ActorUserId = actorUserId,
            Detail = $"Reset {activeDevices.Count} active bound device(s).",
            IpAddress = ipAddress,
            CreatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);
        return activeDevices.Count;
    }

    public async Task<LicenseOwnerUpdateResult> AssignOwnerAsync(
        int licenseId,
        string? targetUserIdentifier,
        string? reason,
        string actorUserId,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        var license = await db.LicenseCodes
            .Include(c => c.OwnerUser)
            .FirstOrDefaultAsync(c => c.Id == licenseId, cancellationToken);
        if (license == null)
        {
            return new LicenseOwnerUpdateResult(false, LicenseOwnerUpdateStatus.LicenseNotFound);
        }

        if (license.Status != LicenseCodeStatus.Issued)
        {
            return new LicenseOwnerUpdateResult(false, LicenseOwnerUpdateStatus.LicenseNotIssued);
        }

        var trimmedTarget = targetUserIdentifier?.Trim();
        if (string.IsNullOrWhiteSpace(trimmedTarget))
        {
            return new LicenseOwnerUpdateResult(false, LicenseOwnerUpdateStatus.UserNotFound);
        }

        var normalizedUpper = trimmedTarget.ToUpperInvariant();
        var targetUser = await db.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(
                u => u.NormalizedEmail == normalizedUpper ||
                     u.NormalizedUserName == normalizedUpper ||
                     u.Id == trimmedTarget,
                cancellationToken);

        if (targetUser == null)
        {
            return new LicenseOwnerUpdateResult(false, LicenseOwnerUpdateStatus.UserNotFound);
        }

        var targetLabel = FormatUserLabel(targetUser);
        if (license.OwnerUserId == targetUser.Id)
        {
            return new LicenseOwnerUpdateResult(true, LicenseOwnerUpdateStatus.AlreadyBoundToTargetUser, targetLabel);
        }

        var previousOwnerId = license.OwnerUserId;
        var previousLabel = license.OwnerUser != null
            ? FormatUserLabel(license.OwnerUser)
            : previousOwnerId ?? "Unbound";
        var now = DateTime.UtcNow;

        license.OwnerUserId = targetUser.Id;
        license.BoundAtUtc = now;
        if (license.Status == LicenseCodeStatus.Issued && !license.SupportStartAtUtc.HasValue)
        {
            license.SupportStartAtUtc = now;
            license.SupportExpiresAtUtc = now.AddYears(1);
        }

        var trimmedReason = string.IsNullOrWhiteSpace(reason) ? "-" : reason.Trim();
        db.LicenseAuditLogs.Add(new LicenseAuditLog
        {
            LicenseCodeId = license.Id,
            Action = previousOwnerId == null ? "OwnerBound" : "OwnerTransferred",
            ActorUserId = actorUserId,
            Detail = $"Owner: {previousLabel} -> {targetLabel}. Reason: {trimmedReason}",
            IpAddress = ipAddress,
            CreatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);
        return new LicenseOwnerUpdateResult(true, LicenseOwnerUpdateStatus.Updated, targetLabel);
    }

    public async Task<LicenseOwnerUpdateResult> UnbindOwnerAsync(
        int licenseId,
        string? reason,
        string actorUserId,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        var license = await db.LicenseCodes
            .Include(c => c.OwnerUser)
            .FirstOrDefaultAsync(c => c.Id == licenseId, cancellationToken);
        if (license == null)
        {
            return new LicenseOwnerUpdateResult(false, LicenseOwnerUpdateStatus.LicenseNotFound);
        }

        if (license.OwnerUserId == null)
        {
            return new LicenseOwnerUpdateResult(false, LicenseOwnerUpdateStatus.AlreadyUnbound);
        }

        var previousLabel = license.OwnerUser != null
            ? FormatUserLabel(license.OwnerUser)
            : license.OwnerUserId;
        var now = DateTime.UtcNow;

        license.OwnerUserId = null;
        license.BoundAtUtc = null;

        var trimmedReason = string.IsNullOrWhiteSpace(reason) ? "-" : reason.Trim();
        db.LicenseAuditLogs.Add(new LicenseAuditLog
        {
            LicenseCodeId = license.Id,
            Action = "OwnerUnbound",
            ActorUserId = actorUserId,
            Detail = $"Unbound owner {previousLabel}. Reason: {trimmedReason}",
            IpAddress = ipAddress,
            CreatedAtUtc = now
        });

        await db.SaveChangesAsync(cancellationToken);
        return new LicenseOwnerUpdateResult(true, LicenseOwnerUpdateStatus.Unbound, previousLabel);
    }

    public async Task<LicenseReplaceResult> RevokeAndReplaceAsync(
        int licenseId,
        string? reason,
        string actorUserId,
        string ipAddress,
        CancellationToken cancellationToken = default)
    {
        var state = await poolService.EnsurePoolInitializedAsync(cancellationToken);
        if (!state.Initiated)
        {
            return new LicenseReplaceResult(false, LicenseReplaceStatus.PoolNotInitiated);
        }

        await IssueLock.WaitAsync(cancellationToken);
        try
        {
            var oldLicense = await db.LicenseCodes
                .FirstOrDefaultAsync(c => c.Id == licenseId, cancellationToken);
            if (oldLicense == null)
            {
                return new LicenseReplaceResult(false, LicenseReplaceStatus.LicenseNotFound);
            }

            if (oldLicense.Status != LicenseCodeStatus.Issued)
            {
                return new LicenseReplaceResult(false, LicenseReplaceStatus.NotEligibleForReplacement);
            }

            var nextCode = await db.LicenseCodes
                .OrderBy(c => c.Id)
                .FirstOrDefaultAsync(
                    c => c.Status == LicenseCodeStatus.InStock &&
                         c.OwnerUserId == null &&
                         c.IssuedAtUtc == null,
                    cancellationToken);
            if (nextCode == null)
            {
                return new LicenseReplaceResult(false, LicenseReplaceStatus.OutOfStock);
            }

            var now = DateTime.UtcNow;
            var trimmedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

            oldLicense.Status = LicenseCodeStatus.Revoked;
            oldLicense.RevokedAtUtc = now;
            oldLicense.RevokedReason = trimmedReason == null
                ? $"Replaced by license #{nextCode.Id}"
                : $"Replaced by license #{nextCode.Id}: {trimmedReason}";

            nextCode.Status = LicenseCodeStatus.Issued;
            nextCode.Channel = oldLicense.Channel == LicenseIssueChannel.None
                ? LicenseIssueChannel.Internal
                : oldLicense.Channel;
            nextCode.IssuedAtUtc = now;
            nextCode.IssuedByUserId = actorUserId;
            nextCode.OwnerUserId = oldLicense.OwnerUserId;
            nextCode.BoundAtUtc = oldLicense.OwnerUserId != null ? now : null;
            nextCode.RecipientNote = oldLicense.RecipientNote;
            nextCode.ExternalOrderId = oldLicense.ExternalOrderId;
            nextCode.CommerceOrderId = oldLicense.CommerceOrderId;
            nextCode.MaxActiveDevices = oldLicense.MaxActiveDevices;
            nextCode.MaxLifetimeDevices = oldLicense.MaxLifetimeDevices;
            nextCode.IssueReason = trimmedReason == null
                ? $"Replacement for revoked license #{oldLicense.Id}"
                : $"Replacement for revoked license #{oldLicense.Id}: {trimmedReason}";

            if (oldLicense.SupportStartAtUtc.HasValue)
            {
                nextCode.SupportStartAtUtc = oldLicense.SupportStartAtUtc;
                nextCode.SupportExpiresAtUtc = oldLicense.SupportExpiresAtUtc;
            }
            else if (nextCode.Channel is LicenseIssueChannel.Website or LicenseIssueChannel.Paddle ||
                     nextCode.BoundAtUtc.HasValue)
            {
                nextCode.SupportStartAtUtc = now;
                nextCode.SupportExpiresAtUtc = now.AddYears(1);
            }

            var oldSuffix = LicenseCodeFormatter.GetSuffix(oldLicense.Code);
            var newSuffix = LicenseCodeFormatter.GetSuffix(nextCode.Code);

            db.LicenseAuditLogs.Add(new LicenseAuditLog
            {
                LicenseCodeId = oldLicense.Id,
                Action = "RevokedAndReplaced",
                ActorUserId = actorUserId,
                Detail = $"Revoked and replaced by license #{nextCode.Id} (...-{newSuffix}). Reason: {trimmedReason ?? "-"}",
                IpAddress = ipAddress,
                CreatedAtUtc = now
            });

            db.LicenseAuditLogs.Add(new LicenseAuditLog
            {
                LicenseCodeId = nextCode.Id,
                Action = "IssuedAsReplacement",
                ActorUserId = actorUserId,
                Detail = $"Issued as replacement for revoked license #{oldLicense.Id} (...-{oldSuffix}). Owner={(nextCode.OwnerUserId ?? "Unbound")}. Reason: {trimmedReason ?? "-"}",
                IpAddress = ipAddress,
                CreatedAtUtc = now
            });

            await db.SaveChangesAsync(cancellationToken);
            return new LicenseReplaceResult(true, LicenseReplaceStatus.Replaced, nextCode);
        }
        finally
        {
            IssueLock.Release();
        }
    }

    private static string FormatUserLabel(User user) =>
        !string.IsNullOrWhiteSpace(user.Email)
            ? $"{user.DisplayName} ({user.Email})"
            : user.DisplayName;

    public static AccountSupportSummary CalculateUnifiedSupportSummary(IEnumerable<LicenseCode> ownedCodes)
    {
        var validCodes = ownedCodes
            .Where(c => c.Status == LicenseCodeStatus.Issued && c.SupportStartAtUtc.HasValue)
            .OrderBy(c => c.SupportStartAtUtc!.Value)
            .ToList();

        if (validCodes.Count == 0)
        {
            return new AccountSupportSummary(false, null, 0);
        }

        DateTime? currentExpiry = null;
        foreach (var code in validCodes)
        {
            var start = code.SupportStartAtUtc!.Value;
            currentExpiry = currentExpiry.HasValue && currentExpiry.Value > start
                ? currentExpiry.Value.AddYears(1)
                : start.AddYears(1);
        }

        var now = DateTime.UtcNow;
        return new AccountSupportSummary(
            HasActiveSupport: currentExpiry.HasValue && currentExpiry.Value > now,
            SupportExpiresAtUtc: currentExpiry,
            ActiveLicenseCount: validCodes.Count);
    }
}
