using System.Globalization;
using Aiursoft.LicenseServer.Authorization;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Models.LicensesViewModels;
using CertificateViewModel = Aiursoft.LicenseServer.Models.MyLicensesViewModels.CertificateViewModel;
using Aiursoft.LicenseServer.Services;
using Aiursoft.LicenseServer.Services.Licensing;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Aiursoft.LicenseServer.Controllers;

[Authorize]
[LimitPerMin]
public class LicensesController(
    UserManager<User> userManager,
    IAuthorizationService authorizationService,
    TemplateDbContext db,
    LicensePoolService poolService,
    LicenseHashIndexService hashIndex,
    LicenseManagementService licenseService,
    IOptions<LicensePoolOptions> poolOptions,
    IStringLocalizer<LicensesController> localizer) : Controller
{
    [Authorize(Policy = AppPermissionNames.CanReadAllLicenses)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Licensing",
        CascadedLinksIcon = "shield-check",
        CascadedLinksOrder = 9997,
        LinkText = "License Pool",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(
        string? searchQuery,
        LicenseCodeStatus? statusFilter,
        int page = 1,
        int pageSize = 50,
        CancellationToken cancellationToken = default)
    {
        var poolState = await poolService.GetPoolStateAsync(cancellationToken);
        var issuedCount = await db.LicenseCodes.CountAsync(c => c.Status == LicenseCodeStatus.Issued, cancellationToken);
        var revokedOrRefundedCount = await db.LicenseCodes.CountAsync(
            c => c.Status == LicenseCodeStatus.Revoked || c.Status == LicenseCodeStatus.Refunded, cancellationToken);
        var inStockCount = poolState is { Initiated: true }
            ? Math.Max(0, poolState.TotalCodes - issuedCount - revokedOrRefundedCount)
            : await db.LicenseCodes.CountAsync(c => c.Status == LicenseCodeStatus.InStock, cancellationToken);
        var activeDevicesCount = await db.LicenseActivations.CountAsync(a => a.IsActive, cancellationToken);
        var nowUtc = DateTime.UtcNow;
        var previewDevicesCount = await db.PreviewActivations.CountAsync(cancellationToken);
        var activePreviewDevicesCount = await db.PreviewActivations.CountAsync(
            p => p.ExpiresAtUtc > nowUtc, cancellationToken);

        List<LicenseCode> licenses;
        var skipQuery = false;
        var query = db.LicenseCodes
            .AsNoTracking()
            .Include(c => c.OwnerUser)
            .Include(c => c.IssuedByUser)
            .Include(c => c.Activations)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var trimmed = searchQuery.Trim();
            if (LicenseCodeFormatter.TryNormalize(trimmed, out var normalized))
            {
                if (hashIndex.IsLoaded && !hashIndex.ContainsCode(normalized))
                {
                    skipQuery = true;
                }
                else
                {
                    query = query.Where(c => c.Code == normalized);
                }
            }
            else
            {
                // Avoid scanning 2M+ unissued InStock rows on free-text searches unless explicitly requested.
                query = statusFilter.HasValue
                    ? query.Where(c => c.Status == statusFilter.Value)
                    : query.Where(c => c.Status != LicenseCodeStatus.InStock);

                var upper = trimmed.ToUpperInvariant();
                query = query.Where(c =>
                    c.Code.Contains(upper) ||
                    (c.ExternalOrderId != null && c.ExternalOrderId.Contains(trimmed)) ||
                    (c.RecipientNote != null && c.RecipientNote.Contains(trimmed)) ||
                    (c.IssueReason != null && c.IssueReason.Contains(trimmed)) ||
                    (c.OwnerUser != null && (c.OwnerUser.Email!.Contains(trimmed) || c.OwnerUser.UserName!.Contains(trimmed))));
            }
        }
        else if (statusFilter.HasValue)
        {
            query = query.Where(c => c.Status == statusFilter.Value);
        }
        else
        {
            query = query.Where(c => c.Status != LicenseCodeStatus.InStock);
        }

        var safePageSize = pageSize is 25 or 50 or 100 ? pageSize : 50;
        int filteredCount;
        if (skipQuery)
        {
            filteredCount = 0;
        }
        else if (string.IsNullOrWhiteSpace(searchQuery))
        {
            filteredCount = statusFilter switch
            {
                null => issuedCount + revokedOrRefundedCount,
                LicenseCodeStatus.Issued => issuedCount,
                LicenseCodeStatus.InStock => inStockCount,
                _ => await query.CountAsync(cancellationToken)
            };
        }
        else
        {
            filteredCount = await query.CountAsync(cancellationToken);
        }

        var totalPages = Math.Max(1, (int)Math.Ceiling((double)filteredCount / safePageSize));
        var safePage = Math.Clamp(page, 1, totalPages);

        var orderedQuery = statusFilter == LicenseCodeStatus.InStock
            ? query.OrderBy(c => c.Id)
            : query.OrderByDescending(c => c.IssuedAtUtc).ThenByDescending(c => c.Id);

        licenses = skipQuery || filteredCount == 0
            ? []
            : await orderedQuery
                .Skip((safePage - 1) * safePageSize)
                .Take(safePageSize)
                .ToListAsync(cancellationToken);

        var canIssue = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var canManage = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageLicenseLimitsAndStatus)).Succeeded;

        var model = new IndexViewModel
        {
            PoolState = poolState,
            IsInitializing = poolService.IsInitializing,
            HashIndexLoaded = hashIndex.IsLoaded,
            HashIndexCount = hashIndex.Count,
            HashIndexMemoryBytes = hashIndex.MemoryBytes,
            InStockCount = inStockCount,
            IssuedCount = issuedCount,
            RevokedOrRefundedCount = revokedOrRefundedCount,
            ActiveDevicesCount = activeDevicesCount,
            PreviewDevicesCount = previewDevicesCount,
            ActivePreviewDevicesCount = activePreviewDevicesCount,
            Licenses = licenses,
            SearchQuery = searchQuery,
            StatusFilter = statusFilter,
            CurrentPage = safePage,
            PageSize = safePageSize,
            FilteredCount = filteredCount,
            CanIssueLicenses = canIssue,
            CanManageLimitsAndStatus = canManage,
            NewlyIssuedCodeDisplay = TempData["NewlyIssuedCodeDisplay"] as string,
            NewlyIssuedLicenseId = TempData["NewlyIssuedLicenseId"] as int?,
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanIssueLicenses)]
    public async Task<IActionResult> Issue(
        LicenseIssueChannel issueChannel,
        string? externalOrderId,
        string? recipientNote,
        string? issueReason,
        int maxActiveDevices = 7,
        int maxLifetimeDevices = 45,
        CancellationToken cancellationToken = default)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        try
        {
            var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var issued = await licenseService.IssueNextCodeAsync(
                channel: issueChannel,
                issuedByUserId: user.Id,
                ownerUserId: null,
                recipientNote: recipientNote,
                externalOrderId: externalOrderId,
                issueReason: issueReason,
                maxActiveDevices: maxActiveDevices,
                maxLifetimeDevices: maxLifetimeDevices,
                ipAddress: ip,
                cancellationToken: cancellationToken);

            TempData["NewlyIssuedCodeDisplay"] = LicenseCodeFormatter.FormatDisplay(issued.Code);
            TempData["NewlyIssuedLicenseId"] = issued.Id;
            TempData["StatusMessage"] = localizer["Activation code issued successfully."].Value;
        }
        catch (InvalidOperationException ex)
        {
            TempData["ErrorMessage"] = ex.Message;
        }

        return RedirectToAction(nameof(Index));
    }

    [Authorize(Policy = AppPermissionNames.CanReadAllLicenses)]
    public async Task<IActionResult> Details(int id, CancellationToken cancellationToken)
    {
        var license = await db.LicenseCodes
            .AsNoTracking()
            .Include(c => c.OwnerUser)
            .Include(c => c.IssuedByUser)
            .Include(c => c.Activations.OrderByDescending(a => a.IsActive).ThenByDescending(a => a.LastActivatedAtUtc))
            .Include(c => c.AuditLogs.OrderByDescending(l => l.CreatedAtUtc))
            .ThenInclude(l => l.ActorUser)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

        if (license == null)
        {
            return NotFound();
        }

        var canManage = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageLicenseLimitsAndStatus)).Succeeded;
        var canIssue = (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanIssueLicenses)).Succeeded;
        var model = new DetailsViewModel
        {
            License = license,
            CanManageLimitsAndStatus = canManage,
            CanIssueLicenses = canIssue,
            EditStatus = license.Status,
            EditMaxActiveDevices = license.MaxActiveDevices,
            EditMaxLifetimeDevices = license.MaxLifetimeDevices,
            StatusMessage = TempData["StatusMessage"] as string,
            ErrorMessage = TempData["ErrorMessage"] as string
        };
        return this.StackView(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageLicenseLimitsAndStatus)]
    public async Task<IActionResult> UpdateControl(
        int id,
        LicenseCodeStatus editStatus,
        int editMaxActiveDevices,
        int editMaxLifetimeDevices,
        string? editReason,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var status = await licenseService.UpdateLicenseControlAsync(
            id, editStatus, editMaxActiveDevices, editMaxLifetimeDevices, editReason, user.Id, ip, cancellationToken);
        if (status == LicenseControlUpdateStatus.LicenseNotFound)
        {
            return NotFound();
        }

        if (status == LicenseControlUpdateStatus.CannotReturnToStock)
        {
            TempData["ErrorMessage"] = localizer["An already issued license cannot be returned to stock. Use Revoked or Refunded instead."].Value;
            return RedirectToAction(nameof(Details), new { id });
        }

        TempData["StatusMessage"] = localizer["License status and limits updated."].Value;
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageLicenseLimitsAndStatus)]
    public async Task<IActionResult> ResetDevices(int id, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var count = await licenseService.ResetAllDevicesAsync(id, user.Id, ip, cancellationToken);
        TempData["StatusMessage"] = string.Format(
            CultureInfo.CurrentUICulture,
            localizer["Reset {0} active bound device(s)."].Value,
            count);
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageLicenseLimitsAndStatus)]
    public async Task<IActionResult> RemoveDevice(int id, int activationId, CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        await licenseService.RemoveDeviceAsync(id, activationId, user.Id, allowAnyOwner: true, ip, cancellationToken);
        TempData["StatusMessage"] = localizer["Device removed."].Value;
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageLicenseLimitsAndStatus)]
    public async Task<IActionResult> BindOwner(
        int id,
        string? targetUserIdentifier,
        string? ownerReason,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await licenseService.AssignOwnerAsync(id, targetUserIdentifier, ownerReason, user.Id, ip, cancellationToken);
        if (result.Status == LicenseOwnerUpdateStatus.LicenseNotFound)
        {
            return NotFound();
        }

        if (result.Success)
        {
            TempData["StatusMessage"] = result.Status == LicenseOwnerUpdateStatus.AlreadyBoundToTargetUser
                ? string.Format(CultureInfo.CurrentUICulture, localizer["This license is already bound to {0}."].Value, result.TargetUserLabel)
                : string.Format(CultureInfo.CurrentUICulture, localizer["License ownership updated to {0}."].Value, result.TargetUserLabel);
        }
        else
        {
            TempData["ErrorMessage"] = result.Status switch
            {
                LicenseOwnerUpdateStatus.LicenseNotIssued => localizer["Only an active issued license can be bound or transferred to an account."].Value,
                LicenseOwnerUpdateStatus.UserNotFound => localizer["No user account matched that email or username."].Value,
                _ => localizer["Could not update license ownership."].Value
            };
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageLicenseLimitsAndStatus)]
    public async Task<IActionResult> UnbindOwner(
        int id,
        string? ownerReason,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await licenseService.UnbindOwnerAsync(id, ownerReason, user.Id, ip, cancellationToken);
        if (result.Status == LicenseOwnerUpdateStatus.LicenseNotFound)
        {
            return NotFound();
        }

        if (result.Success)
        {
            TempData["StatusMessage"] = string.Format(
                CultureInfo.CurrentUICulture,
                localizer["License unbound from {0}. It can now be redeemed by or bound to another account."].Value,
                result.TargetUserLabel);
        }
        else
        {
            TempData["ErrorMessage"] = result.Status == LicenseOwnerUpdateStatus.AlreadyUnbound
                ? localizer["This license is not bound to any account."].Value
                : localizer["Could not unbind license ownership."].Value;
        }

        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanManageLicenseLimitsAndStatus)]
    [Authorize(Policy = AppPermissionNames.CanIssueLicenses)]
    public async Task<IActionResult> RevokeAndReplace(
        int id,
        string? replaceReason,
        CancellationToken cancellationToken)
    {
        var user = await userManager.GetUserAsync(User);
        if (user == null)
        {
            return Challenge();
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = await licenseService.RevokeAndReplaceAsync(id, replaceReason, user.Id, ip, cancellationToken);
        if (result.Status == LicenseReplaceStatus.LicenseNotFound)
        {
            return NotFound();
        }

        if (result.Success && result.ReplacementLicense != null)
        {
            var newCodeDisplay = LicenseCodeFormatter.FormatDisplay(result.ReplacementLicense.Code);
            TempData["StatusMessage"] = string.Format(
                CultureInfo.CurrentUICulture,
                localizer["License #{0} has been revoked and replaced with this new activation code ({1})."].Value,
                id,
                newCodeDisplay);
            return RedirectToAction(nameof(Details), new { id = result.ReplacementLicense.Id });
        }

        TempData["ErrorMessage"] = result.Status switch
        {
            LicenseReplaceStatus.NotEligibleForReplacement => localizer["Only an active issued license can be revoked and replaced."].Value,
            LicenseReplaceStatus.PoolNotInitiated => localizer["License pool is not initiated yet."].Value,
            LicenseReplaceStatus.OutOfStock => localizer["No available activation codes left in stock."].Value,
            _ => localizer["Could not revoke and replace this license."].Value
        };
        return RedirectToAction(nameof(Details), new { id });
    }

    [Authorize(Policy = AppPermissionNames.CanReadAllLicenses)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Licensing",
        CascadedLinksIcon = "shield-check",
        CascadedLinksOrder = 9997,
        LinkText = "Preview Activations",
        LinkOrder = 2)]
    public async Task<IActionResult> Preview(
        string? searchQuery,
        string? statusFilter,
        int page = 1,
        CancellationToken cancellationToken = default)
    {
        const int pageSize = 50;
        var nowUtc = DateTime.UtcNow;
        var last24hUtc = nowUtc.AddHours(-24);
        var last7dUtc = nowUtc.AddDays(-7);

        var totalUnique = await db.PreviewActivations.CountAsync(cancellationToken);
        var activeCount = await db.PreviewActivations.CountAsync(p => p.ExpiresAtUtc > nowUtc, cancellationToken);
        var expiredCount = Math.Max(0, totalUnique - activeCount);
        var totalEvents = totalUnique > 0
            ? await db.PreviewActivations.SumAsync(p => p.ActivationCount, cancellationToken)
            : 0;
        var new24h = await db.PreviewActivations.CountAsync(p => p.FirstActivatedAtUtc >= last24hUtc, cancellationToken);
        var new7d = await db.PreviewActivations.CountAsync(p => p.FirstActivatedAtUtc >= last7dUtc, cancellationToken);

        var topMotherboards = await db.PreviewActivations
            .AsNoTracking()
            .GroupBy(p => p.MotherboardModel)
            .Select(g => new PreviewMotherboardStat
            {
                MotherboardModel = g.Key,
                DeviceCount = g.Count()
            })
            .OrderByDescending(x => x.DeviceCount)
            .ThenBy(x => x.MotherboardModel)
            .Take(6)
            .ToListAsync(cancellationToken);

        var normalizedStatus = (statusFilter ?? "all").Trim().ToLowerInvariant();
        if (normalizedStatus is not ("all" or "active" or "expired"))
        {
            normalizedStatus = "all";
        }

        var query = db.PreviewActivations.AsNoTracking().AsQueryable();
        if (normalizedStatus == "active")
        {
            query = query.Where(p => p.ExpiresAtUtc > nowUtc);
        }
        else if (normalizedStatus == "expired")
        {
            query = query.Where(p => p.ExpiresAtUtc <= nowUtc);
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            var trimmed = searchQuery.Trim();
            query = query.Where(p =>
                p.Hostname.Contains(trimmed) ||
                p.MotherboardModel.Contains(trimmed) ||
                p.LastIpAddress.Contains(trimmed) ||
                p.HardwareFingerprintHash.Contains(trimmed));
        }

        var filteredCount = await query.CountAsync(cancellationToken);
        var totalPages = Math.Max(1, (int)Math.Ceiling((double)filteredCount / pageSize));
        var safePage = Math.Clamp(page, 1, totalPages);

        var items = await query
            .OrderByDescending(p => p.LastActivatedAtUtc)
            .ThenByDescending(p => p.Id)
            .Skip((safePage - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        foreach (var item in items)
        {
            item.FirstActivatedAtUtc = EnsureUtc(item.FirstActivatedAtUtc);
            item.LastActivatedAtUtc = EnsureUtc(item.LastActivatedAtUtc);
            item.ExpiresAtUtc = EnsureUtc(item.ExpiresAtUtc);
        }

        var opts = poolOptions.Value;
        var previewCodeDisplay = LicenseCodeFormatter.TryNormalize(opts.PreviewActivationCode, out var normCode)
            ? LicenseCodeFormatter.FormatDisplay(normCode)
            : opts.PreviewActivationCode;

        var model = new PreviewViewModel
        {
            AllowPreviewActivationCode = opts.AllowPreviewActivationCode,
            PreviewActivationCodeDisplay = previewCodeDisplay,
            PreviewDurationDays = Math.Clamp(opts.PreviewDurationDays, 1, 365),
            TotalUniqueDevices = totalUnique,
            ActiveDevicesCount = activeCount,
            ExpiredDevicesCount = expiredCount,
            TotalActivationEvents = totalEvents,
            NewLast24HoursCount = new24h,
            NewLast7DaysCount = new7d,
            TopMotherboards = topMotherboards,
            Activations = items,
            SearchQuery = searchQuery,
            StatusFilter = normalizedStatus,
            CurrentPage = safePage,
            PageSize = pageSize,
            FilteredCount = filteredCount,
            NowUtc = nowUtc
        };
        return this.StackView(model);
    }

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    [Authorize(Policy = AppPermissionNames.CanReadAllLicenses)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Licensing",
        CascadedLinksIcon = "shield-check",
        CascadedLinksOrder = 9997,
        LinkText = "Verify & Test",
        LinkOrder = 3)]
    public IActionResult Verify(string? code)
    {
        return this.StackView(new VerifyViewModel
        {
            ActivationCode = code,
            HwFingerprintHash = "demo-hw-fp-0001",
            BoardModelHash = "demo-board-hash-0001",
            MotherboardModel = "ASUSTeK ProArt X870E",
            Hostname = "anduinos-workstation"
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [Authorize(Policy = AppPermissionNames.CanReadAllLicenses)]
    public async Task<IActionResult> Verify(
        VerifyViewModel model,
        string actionType,
        CancellationToken cancellationToken)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        switch (actionType)
        {
            case "precheck":
                model.PrecheckResult = await licenseService.PrecheckAsync(
                    model.ActivationCode, model.HwFingerprintHash, cancellationToken);
                break;
            case "activate":
                model.ActivateResult = await licenseService.ActivateAsync(
                    model.ActivationCode,
                    model.HwFingerprintHash,
                    model.BoardModelHash,
                    model.MotherboardModel,
                    model.Hostname,
                    ip,
                    cancellationToken);
                if (model.ActivateResult.Envelope != null)
                {
                    model.SignedPayloadBase64 = model.ActivateResult.Envelope.Payload;
                    model.SignedSignatureBase64 = model.ActivateResult.Envelope.Signature;
                }
                break;
            case "verify-envelope":
                model.VerifyResult = await licenseService.VerifyEnvelopeAsync(
                    model.SignedPayloadBase64, model.SignedSignatureBase64, cancellationToken);
                break;
        }

        return this.StackView(model);
    }

    [Authorize(Policy = AppPermissionNames.CanReadAllLicenses)]
    [HttpGet]
    public async Task<IActionResult> Certificate(int id, CancellationToken cancellationToken)
    {
        var license = await db.LicenseCodes
            .AsNoTracking()
            .Include(c => c.OwnerUser)
            .Include(c => c.CommerceOrder)
            .FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

        if (license == null || license.Status != LicenseCodeStatus.Issued)
        {
            return NotFound();
        }

        var holderName = !string.IsNullOrWhiteSpace(license.OwnerUser?.DisplayName)
            ? license.OwnerUser.DisplayName
            : !string.IsNullOrWhiteSpace(license.RecipientNote)
                ? license.RecipientNote
                : !string.IsNullOrWhiteSpace(license.OwnerUser?.Email)
                    ? license.OwnerUser.Email
                    : license.CommerceOrder?.CustomerEmail;
        var isSandbox = license.CommerceOrder?.Environment == CommerceEnvironment.Sandbox;

        var model = CertificateViewModel.FromLicense(
            license: license,
            poolOptions: poolOptions.Value,
            holderName: holderName,
            isSandboxOrder: isSandbox,
            backUrl: Url.Action(nameof(Details), "Licenses", new { id = license.Id }) ?? $"/Licenses/Details/{license.Id}",
            backLabel: "Back to License Details");

        return View("~/Views/Shared/LicenseCertificate.cshtml", model);
    }
}
