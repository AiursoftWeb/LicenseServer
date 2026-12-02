using System.Buffers.Binary;
using System.Data;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Aiursoft.CSTools.Tools;
using Aiursoft.LicenseServer.Configuration;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.FileStorage;
using Aiursoft.Scanner.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Aiursoft.LicenseServer.Services.Licensing;

public class LicensePoolService(
    IServiceScopeFactory scopeFactory,
    StorageRootPathProvider storageRootPathProvider,
    LicenseSigningService signingService,
    LicenseHashIndexService hashIndex,
    IOptions<LicensePoolOptions> options,
    ILogger<LicensePoolService> logger) : ISingletonDependency
{
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _isInitializing;

    public bool IsInitializing => _isInitializing;

    public string GetArchiveDirectory()
    {
        return Path.Combine(storageRootPathProvider.GetStorageRootPath(), "license-archive");
    }

    public string GetLicensesBinPath()
    {
        return Path.Combine(GetArchiveDirectory(), "licenses.bin");
    }

    public string GetLicensesSigPath()
    {
        return Path.Combine(GetArchiveDirectory(), "licenses.bin.sig");
    }

    public string GetPublicKeyPath()
    {
        return Path.Combine(GetArchiveDirectory(), "pro-public.key");
    }

    public int GetEffectivePoolSize()
    {
        var configured = options.Value.PoolSize;
        if (EntryExtends.IsInUnitTests() && configured > 1_000)
        {
            return 100;
        }

        return Math.Max(1, configured);
    }

    public async Task<LicensePoolState?> GetPoolStateAsync(CancellationToken cancellationToken = default)
    {
        if (hashIndex.TryGetCachedPoolState(out var cached) && cached is { Initiated: true })
        {
            return cached;
        }

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        return await db.LicensePoolStates.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, cancellationToken);
    }

    public async Task<LicensePoolState> EnsurePoolInitializedAsync(CancellationToken cancellationToken = default)
    {
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

            var state = await db.LicensePoolStates.FirstOrDefaultAsync(s => s.Id == 1, cancellationToken);
            if (state == null)
            {
                state = new LicensePoolState
                {
                    Id = 1,
                    Initiated = false,
                    ProductEdition = options.Value.ProductEdition,
                    HashPrefix = options.Value.HashPrefix,
                    SigningKeyId = options.Value.SigningKeyId
                };
                db.LicensePoolStates.Add(state);
                await db.SaveChangesAsync(cancellationToken);
            }

            if (state.Initiated)
            {
                if (!File.Exists(GetLicensesBinPath()) || !File.Exists(GetPublicKeyPath()))
                {
                    logger.LogInformation("License pool is initiated in database, rebuilding archive files on disk...");
                    await RebuildArchiveFilesFromDatabaseAsync(db, state, cancellationToken);
                }
                else if (!hashIndex.IsLoaded)
                {
                    var loaded = await hashIndex.TryLoadFromArchiveFileAsync(
                        GetLicensesBinPath(), state, cancellationToken);
                    if (!loaded)
                    {
                        logger.LogWarning("Rebuilding license archive files from database after hash index load failure...");
                        await RebuildArchiveFilesFromDatabaseAsync(db, state, cancellationToken);
                    }
                }

                return state;
            }

            _isInitializing = true;
            try
            {
                var sw = Stopwatch.StartNew();
                var poolSize = GetEffectivePoolSize();
                logger.LogInformation("Initializing license pool with {PoolSize} codes for {Edition}...",
                    poolSize, state.ProductEdition);

                if (string.IsNullOrWhiteSpace(state.SigningPublicKeyBase64) ||
                    string.IsNullOrWhiteSpace(state.SigningPrivateKeyProtected))
                {
                    var (pubKey, protectedPrivKey) = signingService.GenerateKeyPair();
                    state.SigningPublicKeyBase64 = pubKey;
                    state.SigningPrivateKeyProtected = protectedPrivKey;
                    await db.SaveChangesAsync(cancellationToken);
                }

                // Clean up any partial rows left behind by an interrupted previous initialization.
                await ClearPartialLicenseCodesAsync(db, cancellationToken);

                var generatedCodes = new string[poolSize];
                var generatedHashes = new ulong[poolSize];
                var seenCodes = new HashSet<string>(poolSize, StringComparer.Ordinal);
                var seenHashes = new HashSet<ulong>(poolSize);

                for (var i = 0; i < poolSize; i++)
                {
                    string code;
                    ulong hash64;
                    do
                    {
                        code = LicenseCodeFormatter.GenerateRandomCode();
                        hash64 = LicenseCodeFormatter.ComputeHash64(state.HashPrefix, code);
                    } while (!seenCodes.Add(code) || !seenHashes.Add(hash64));

                    generatedCodes[i] = code;
                    generatedHashes[i] = hash64;
                }

                await BulkInsertLicenseCodesAsync(
                    db,
                    generatedCodes,
                    generatedHashes,
                    state.ProductEdition,
                    options.Value.DefaultMaxActiveDevices,
                    options.Value.DefaultMaxLifetimeDevices,
                    cancellationToken);

                Array.Sort(generatedHashes);
                var (archiveSha256, archiveSig) = await WriteArchiveFilesAsync(
                    generatedHashes,
                    state.ProductEdition,
                    state.SigningPublicKeyBase64,
                    state.SigningPrivateKeyProtected,
                    cancellationToken);

                state.TotalCodes = poolSize;
                state.ArchiveSha256 = archiveSha256;
                state.ArchiveSignatureBase64 = archiveSig;
                state.InitiatedAtUtc = DateTime.UtcNow;
                state.Initiated = true;
                await db.SaveChangesAsync(cancellationToken);

                hashIndex.LoadFromSortedHashes(generatedHashes, state);

                sw.Stop();
                logger.LogInformation(
                    "License pool initialization completed: {PoolSize} codes generated and archived in {ElapsedMs} ms (SHA-256: {Sha256}).",
                    poolSize, sw.ElapsedMilliseconds, archiveSha256);

                return state;
            }
            finally
            {
                _isInitializing = false;
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private async Task RebuildArchiveFilesFromDatabaseAsync(
        TemplateDbContext db,
        LicensePoolState state,
        CancellationToken cancellationToken)
    {
        var rawHashes = await db.LicenseCodes
            .AsNoTracking()
            .Select(c => c.Hash64)
            .ToListAsync(cancellationToken);
        var sorted = new ulong[rawHashes.Count];
        for (var i = 0; i < rawHashes.Count; i++)
        {
            sorted[i] = unchecked((ulong)rawHashes[i]);
        }

        Array.Sort(sorted);
        var (archiveSha256, archiveSig) = await WriteArchiveFilesAsync(
            sorted,
            state.ProductEdition,
            state.SigningPublicKeyBase64,
            state.SigningPrivateKeyProtected,
            cancellationToken);

        if (state.ArchiveSha256 != archiveSha256 || state.ArchiveSignatureBase64 != archiveSig)
        {
            state.ArchiveSha256 = archiveSha256;
            state.ArchiveSignatureBase64 = archiveSig;
            await db.SaveChangesAsync(cancellationToken);
        }

        hashIndex.LoadFromSortedHashes(sorted, state);
    }

    private static async Task ClearPartialLicenseCodesAsync(TemplateDbContext db, CancellationToken cancellationToken)
    {
        if (!await db.LicenseCodes.AnyAsync(cancellationToken))
        {
            return;
        }

        if (db.Database.IsRelational())
        {
            await db.LicenseCodes.ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            db.LicenseCodes.RemoveRange(db.LicenseCodes);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private static async Task BulkInsertLicenseCodesAsync(
        TemplateDbContext db,
        string[] codes,
        ulong[] hashes,
        string productEdition,
        int defaultMaxActiveDevices,
        int defaultMaxLifetimeDevices,
        CancellationToken cancellationToken)
    {
        var provider = db.Database.ProviderName ?? string.Empty;
        if (!db.Database.IsRelational())
        {
            var entities = new List<LicenseCode>(codes.Length);
            for (var i = 0; i < codes.Length; i++)
            {
                entities.Add(new LicenseCode
                {
                    Code = codes[i],
                    Hash64 = unchecked((long)hashes[i]),
                    ProductEdition = productEdition,
                    Status = LicenseCodeStatus.InStock,
                    Channel = LicenseIssueChannel.None,
                    MaxActiveDevices = defaultMaxActiveDevices,
                    MaxLifetimeDevices = defaultMaxLifetimeDevices
                });
            }

            db.LicenseCodes.AddRange(entities);
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var connection = db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
        {
            await connection.OpenAsync(cancellationToken);
        }

        try
        {
            if (provider.Contains("Sqlite", StringComparison.OrdinalIgnoreCase))
            {
                await BulkInsertSqliteAsync(
                    connection, codes, hashes, productEdition,
                    defaultMaxActiveDevices, defaultMaxLifetimeDevices, cancellationToken);
            }
            else
            {
                await BulkInsertMySqlAsync(
                    connection, codes, hashes, productEdition,
                    defaultMaxActiveDevices, defaultMaxLifetimeDevices, cancellationToken);
            }
        }
        finally
        {
            if (shouldClose)
            {
                await connection.CloseAsync();
            }
        }
    }

    private static async Task BulkInsertSqliteAsync(
        System.Data.Common.DbConnection connection,
        string[] codes,
        ulong[] hashes,
        string productEdition,
        int defaultMaxActiveDevices,
        int defaultMaxLifetimeDevices,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            "INSERT INTO \"LicenseCodes\" (\"Code\", \"Hash64\", \"ProductEdition\", \"Status\", \"Channel\", \"MaxActiveDevices\", \"MaxLifetimeDevices\") " +
            "VALUES ($code, $hash64, $edition, 0, 0, $maxActive, $maxLifetime);";

        var pCode = command.CreateParameter();
        pCode.ParameterName = "$code";
        command.Parameters.Add(pCode);

        var pHash = command.CreateParameter();
        pHash.ParameterName = "$hash64";
        command.Parameters.Add(pHash);

        var pEdition = command.CreateParameter();
        pEdition.ParameterName = "$edition";
        pEdition.Value = productEdition;
        command.Parameters.Add(pEdition);

        var pMaxActive = command.CreateParameter();
        pMaxActive.ParameterName = "$maxActive";
        pMaxActive.Value = defaultMaxActiveDevices;
        command.Parameters.Add(pMaxActive);

        var pMaxLifetime = command.CreateParameter();
        pMaxLifetime.ParameterName = "$maxLifetime";
        pMaxLifetime.Value = defaultMaxLifetimeDevices;
        command.Parameters.Add(pMaxLifetime);

        await command.PrepareAsync(cancellationToken);

        for (var i = 0; i < codes.Length; i++)
        {
            pCode.Value = codes[i];
            pHash.Value = unchecked((long)hashes[i]);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task BulkInsertMySqlAsync(
        System.Data.Common.DbConnection connection,
        string[] codes,
        ulong[] hashes,
        string productEdition,
        int defaultMaxActiveDevices,
        int defaultMaxLifetimeDevices,
        CancellationToken cancellationToken)
    {
        const int batchSize = 2000;
        var escapedEdition = productEdition.Replace("'", "''");

        for (var offset = 0; offset < codes.Length; offset += batchSize)
        {
            var count = Math.Min(batchSize, codes.Length - offset);
            var sb = new StringBuilder(count * 64);
            sb.Append(
                "INSERT INTO `LicenseCodes` (`Code`, `Hash64`, `ProductEdition`, `Status`, `Channel`, `MaxActiveDevices`, `MaxLifetimeDevices`) VALUES ");
            for (var j = 0; j < count; j++)
            {
                if (j > 0)
                {
                    sb.Append(',');
                }

                var idx = offset + j;
                sb.Append("('")
                    .Append(codes[idx])
                    .Append("',")
                    .Append(unchecked((long)hashes[idx]))
                    .Append(",'")
                    .Append(escapedEdition)
                    .Append("',0,0,")
                    .Append(defaultMaxActiveDevices)
                    .Append(',')
                    .Append(defaultMaxLifetimeDevices)
                    .Append(')');
            }

            sb.Append(';');

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sb.ToString();
            await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
    }

    private async Task<(string archiveSha256Hex, string archiveSigBase64)> WriteArchiveFilesAsync(
        ulong[] sortedHashes,
        string productEdition,
        string publicKeyBase64,
        string protectedPrivateKey,
        CancellationToken cancellationToken)
    {
        var dir = GetArchiveDirectory();
        Directory.CreateDirectory(dir);

        var binPath = GetLicensesBinPath();
        var binTempPath = binPath + ".tmp";

        var buffer = new byte[sortedHashes.Length * 8];
        for (var i = 0; i < sortedHashes.Length; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(i * 8, 8), sortedHashes[i]);
        }

        await File.WriteAllBytesAsync(binTempPath, buffer, cancellationToken);
        File.Move(binTempPath, binPath, overwrite: true);

        var sha256Hex = Convert.ToHexStringLower(SHA256.HashData(buffer));
        var signMessage = Encoding.UTF8.GetBytes($"{productEdition}:v1:{sha256Hex}");
        var sigBase64 = signingService.SignData(signMessage, protectedPrivateKey);

        var sigTempPath = GetLicensesSigPath() + ".tmp";
        await File.WriteAllTextAsync(sigTempPath, sigBase64, cancellationToken);
        File.Move(sigTempPath, GetLicensesSigPath(), overwrite: true);

        var pubTempPath = GetPublicKeyPath() + ".tmp";
        await File.WriteAllTextAsync(pubTempPath, publicKeyBase64, cancellationToken);
        File.Move(pubTempPath, GetPublicKeyPath(), overwrite: true);

        return (sha256Hex, sigBase64);
    }
}
