using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.Scanner.Abstractions;

namespace Aiursoft.LicenseServer.Services.Licensing;

/// <summary>
/// Singleton in-memory sorted 64-bit hash index (implicit balanced binary search tree over a contiguous ulong[] array).
/// For 2,097,152 (2^21) codes this occupies exactly 16.00 MiB as a single LOH array with zero GC pointer traversal
/// and allows lock-free O(log2 N) (&lt;= 21 comparisons) fast-reject of invalid activation codes with zero DB queries.
/// </summary>
public class LicenseHashIndexService(ILogger<LicenseHashIndexService> logger) : ISingletonDependency
{
    private sealed record HashIndexSnapshot(
        string HashPrefix,
        ulong[] SortedHashes,
        LicensePoolState PoolState);

    private volatile HashIndexSnapshot? _snapshot;

    public bool IsLoaded => _snapshot != null;

    public int Count => _snapshot?.SortedHashes.Length ?? 0;

    public long MemoryBytes => (long)Count * sizeof(ulong);

    public bool TryGetCachedPoolState(out LicensePoolState? state)
    {
        var snap = _snapshot;
        if (snap == null)
        {
            state = null;
            return false;
        }

        state = snap.PoolState;
        return true;
    }

    public bool ContainsHash(ulong hash64)
    {
        var snap = _snapshot;
        if (snap == null || snap.SortedHashes.Length == 0)
        {
            return false;
        }

        return Array.BinarySearch(snap.SortedHashes, hash64) >= 0;
    }

    public bool ContainsCode(string normalizedCode)
    {
        var snap = _snapshot;
        if (snap == null || snap.SortedHashes.Length == 0 || string.IsNullOrWhiteSpace(normalizedCode))
        {
            return false;
        }

        var hash64 = LicenseCodeFormatter.ComputeHash64(snap.HashPrefix, normalizedCode);
        return Array.BinarySearch(snap.SortedHashes, hash64) >= 0;
    }

    public void LoadFromSortedHashes(ulong[] sortedHashes, LicensePoolState poolState)
    {
        var detachedState = ClonePoolState(poolState);
        var copy = new ulong[sortedHashes.Length];
        Array.Copy(sortedHashes, copy, sortedHashes.Length);
        _snapshot = new HashIndexSnapshot(detachedState.HashPrefix, copy, detachedState);

        logger.LogInformation(
            "In-memory license hash index loaded: {Count} hashes ({SizeMiB:F2} MiB).",
            copy.Length,
            (double)copy.Length * sizeof(ulong) / (1024 * 1024));
    }

    public async Task<bool> TryLoadFromArchiveFileAsync(
        string licensesBinPath,
        LicensePoolState poolState,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(licensesBinPath))
        {
            return false;
        }

        var sw = Stopwatch.StartNew();
        var bytes = await File.ReadAllBytesAsync(licensesBinPath, cancellationToken);
        if (bytes.Length == 0 || bytes.Length % sizeof(ulong) != 0)
        {
            logger.LogWarning(
                "Archive file {Path} has invalid byte length {Length}; falling back to database rebuild.",
                licensesBinPath, bytes.Length);
            return false;
        }

        var count = bytes.Length / sizeof(ulong);
        if (poolState.TotalCodes > 0 && count != poolState.TotalCodes)
        {
            logger.LogWarning(
                "Archive file {Path} contains {Actual} hashes but pool state expects {Expected}; falling back to database rebuild.",
                licensesBinPath, count, poolState.TotalCodes);
            return false;
        }

        if (!string.IsNullOrWhiteSpace(poolState.ArchiveSha256))
        {
            var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actualSha256, poolState.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Archive file {Path} SHA-256 mismatch (expected {Expected}, got {Actual}); falling back to database rebuild.",
                    licensesBinPath, poolState.ArchiveSha256, actualSha256);
                return false;
            }
        }

        var hashes = new ulong[count];
        for (var i = 0; i < count; i++)
        {
            var value = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(i * sizeof(ulong), sizeof(ulong)));
            if (i > 0 && value <= hashes[i - 1])
            {
                logger.LogWarning(
                    "Archive file {Path} is not strictly sorted ascending at index {Index}; falling back to database rebuild.",
                    licensesBinPath, i);
                return false;
            }

            hashes[i] = value;
        }

        var detachedState = ClonePoolState(poolState);
        _snapshot = new HashIndexSnapshot(detachedState.HashPrefix, hashes, detachedState);

        sw.Stop();
        logger.LogInformation(
            "In-memory license hash index warmed from {Path}: {Count} hashes ({SizeMiB:F2} MiB) in {ElapsedMs} ms.",
            licensesBinPath,
            count,
            (double)bytes.Length / (1024 * 1024),
            sw.ElapsedMilliseconds);
        return true;
    }

    public void Clear()
    {
        _snapshot = null;
    }

    private static LicensePoolState ClonePoolState(LicensePoolState source) => new()
    {
        Id = source.Id,
        Initiated = source.Initiated,
        ProductEdition = source.ProductEdition,
        HashPrefix = source.HashPrefix,
        TotalCodes = source.TotalCodes,
        SigningKeyId = source.SigningKeyId,
        SigningPublicKeyBase64 = source.SigningPublicKeyBase64,
        SigningPrivateKeyProtected = source.SigningPrivateKeyProtected,
        ArchiveSha256 = source.ArchiveSha256,
        ArchiveSignatureBase64 = source.ArchiveSignatureBase64,
        InitiatedAtUtc = source.InitiatedAtUtc
    };
}
