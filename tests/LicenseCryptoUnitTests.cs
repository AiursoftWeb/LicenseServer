using System.Buffers.Binary;
using System.Security.Cryptography;
using Aiursoft.LicenseServer.Entities;
using Aiursoft.LicenseServer.Services.Licensing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public class LicenseCryptoUnitTests
{
    [TestMethod]
    public void CrockfordCodeGenerationNormalizationAndHashWork()
    {
        var raw = LicenseCodeFormatter.GenerateRandomCode();
        Assert.AreEqual(20, raw.Length);
        Assert.IsTrue(LicenseCodeFormatter.TryNormalize(raw, out var normalized));
        Assert.AreEqual(raw, normalized);

        var display = LicenseCodeFormatter.FormatDisplay(raw);
        Assert.AreEqual(23, display.Length);
        Assert.AreEqual('-', display[5]);
        Assert.AreEqual('-', display[11]);
        Assert.AreEqual('-', display[17]);

        // Ambiguous Crockford characters: O->0, I/L->1, lowercase, whitespace, hyphens.
        var messy = display.ToLowerInvariant().Replace('0', 'o').Replace('1', 'l').Replace("-", " - ");
        Assert.IsTrue(LicenseCodeFormatter.TryNormalize(messy, out var fromMessy));
        Assert.AreEqual(raw, fromMessy);

        // Wrong length or invalid Crockford characters rejected.
        Assert.IsFalse(LicenseCodeFormatter.TryNormalize("SHORT", out _));
        Assert.IsFalse(LicenseCodeFormatter.TryNormalize("UUUUUUUUUUUUUUUUUUUU", out _));

        // Masking preserves only last 4 chars.
        var masked = LicenseCodeFormatter.FormatMasked(raw);
        Assert.EndsWith(raw[^4..], masked);
        Assert.DoesNotContain(raw[..5], masked);

        // Hash64 is deterministic and matches SHA-256("AnduinOS-Pro-2:" + raw) last 8 bytes big-endian.
        const string prefix = "AnduinOS-Pro-2:";
        var h1 = LicenseCodeFormatter.ComputeHash64(prefix, raw);
        var h2 = LicenseCodeFormatter.ComputeHash64(prefix, raw);
        Assert.AreEqual(h1, h2);
        var digest = SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{prefix}{raw}"));
        var expected = BinaryPrimitives.ReadUInt64BigEndian(digest.AsSpan(24, 8));
        Assert.AreEqual(expected, h1);
    }

    [TestMethod]
    public void Ed25519SigningAndEnvelopeVerificationWork()
    {
        var dp = DataProtectionProvider.Create("LicenseCryptoUnitTests");
        var signing = new LicenseSigningService(dp);
        var (pubB64, protectedPriv) = signing.GenerateKeyPair();

        var message = "anduinos-pro-2:v1:deadbeef"u8.ToArray();
        var sig = signing.SignData(message, protectedPriv);
        Assert.IsTrue(signing.VerifyData(message, sig, pubB64));

        // Tampered message fails verification.
        var tampered = "anduinos-pro-2:v1:deadbeee"u8.ToArray();
        Assert.IsFalse(signing.VerifyData(tampered, sig, pubB64));

        // Signed license envelope roundtrip + tamper detection.
        var payload = new SignedLicensePayload(
            SchemaVersion: 1,
            KeyId: "pro-v1",
            ProductEdition: "anduinos-pro-2",
            LicenseId: 42,
            LicenseCodeSuffix: "AB12",
            BoardModelHash: "board-hash",
            HwFingerprintHash: "hw-hash",
            ActivatedAt: new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc).ToString("O"));
        var envelope = signing.SignLicensePayload(payload, protectedPriv);
        var (isValid, verified) = signing.VerifyLicenseEnvelope(envelope.Payload, envelope.Signature, pubB64);
        Assert.IsTrue(isValid);
        Assert.IsNotNull(verified);
        Assert.AreEqual(42, verified.LicenseId);
        Assert.AreEqual("AB12", verified.LicenseCodeSuffix);

        // Tampered signature fails envelope verification.
        var badSigBytes = Convert.FromBase64String(envelope.Signature);
        badSigBytes[0] ^= 0xFF;
        var (badValid, _) = signing.VerifyLicenseEnvelope(
            envelope.Payload, Convert.ToBase64String(badSigBytes), pubB64);
        Assert.IsFalse(badValid);
    }

    [TestMethod]
    public void UnifiedSupportSummaryStacksMultipleLicensesChronologically()
    {
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var licenses = new[]
        {
            new LicenseCode
            {
                Id = 1,
                Code = "AAAAAAAAAAAAAAAAAAAA",
                Status = LicenseCodeStatus.Issued,
                Channel = LicenseIssueChannel.Website,
                IssuedAtUtc = t0,
                SupportStartAtUtc = t0,
                SupportExpiresAtUtc = t0.AddYears(1)
            },
            new LicenseCode
            {
                Id = 2,
                Code = "BBBBBBBBBBBBBBBBBBBB",
                Status = LicenseCodeStatus.Issued,
                Channel = LicenseIssueChannel.Gift,
                IssuedAtUtc = t0.AddMonths(3),
                SupportStartAtUtc = t0.AddMonths(6),
                SupportExpiresAtUtc = t0.AddMonths(6).AddYears(1)
            },
            // Revoked license should NOT extend support!
            new LicenseCode
            {
                Id = 3,
                Code = "CCCCCCCCCCCCCCCCCCCC",
                Status = LicenseCodeStatus.Revoked,
                Channel = LicenseIssueChannel.Website,
                IssuedAtUtc = t0.AddMonths(1),
                SupportStartAtUtc = t0.AddMonths(1),
                SupportExpiresAtUtc = t0.AddMonths(1).AddYears(1)
            }
        };

        var summary = LicenseManagementService.CalculateUnifiedSupportSummary(licenses);
        Assert.AreEqual(2, summary.ActiveLicenseCount);
        // License 1 covers [2026-01-01, 2027-01-01); License 2 starts 2026-07-01 (< 2027-01-01), so stacks to 2028-01-01!
        Assert.AreEqual(t0.AddYears(2), summary.SupportExpiresAtUtc);
    }

    [TestMethod]
    public async Task HashIndexServiceLoadsValidatesAndRejectsCorruptArchives()
    {
        var index = new LicenseHashIndexService(NullLogger<LicenseHashIndexService>.Instance);
        Assert.IsFalse(index.IsLoaded);
        Assert.AreEqual(0, index.Count);
        Assert.IsFalse(index.ContainsCode("00000000000000000000"));

        const string prefix = "AnduinOS-Pro-2:";
        var codes = Enumerable.Range(0, 32).Select(_ => LicenseCodeFormatter.GenerateRandomCode()).Distinct().ToArray();
        var hashes = codes.Select(c => LicenseCodeFormatter.ComputeHash64(prefix, c)).OrderBy(h => h).ToArray();

        var binBytes = new byte[hashes.Length * sizeof(ulong)];
        for (var i = 0; i < hashes.Length; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(binBytes.AsSpan(i * sizeof(ulong), sizeof(ulong)), hashes[i]);
        }

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(binBytes));
        var state = new LicensePoolState
        {
            Id = 1,
            Initiated = true,
            ProductEdition = "anduinos-pro-2",
            HashPrefix = prefix,
            TotalCodes = hashes.Length,
            ArchiveSha256 = sha256
        };

        var tempFile = Path.Combine(Path.GetTempPath(), $"licenses-index-test-{Guid.NewGuid():N}.bin");
        try
        {
            await File.WriteAllBytesAsync(tempFile, binBytes);

            // 1. Happy path archive load
            Assert.IsTrue(await index.TryLoadFromArchiveFileAsync(tempFile, state));
            Assert.IsTrue(index.IsLoaded);
            Assert.AreEqual(hashes.Length, index.Count);
            Assert.AreEqual((long)hashes.Length * sizeof(ulong), index.MemoryBytes);
            Assert.IsTrue(index.TryGetCachedPoolState(out var cachedState));
            Assert.IsNotNull(cachedState);
            Assert.AreEqual(sha256, cachedState.ArchiveSha256);

            foreach (var code in codes)
            {
                Assert.IsTrue(index.ContainsCode(code));
                Assert.IsTrue(index.ContainsHash(LicenseCodeFormatter.ComputeHash64(prefix, code)));
            }

            Assert.IsFalse(index.ContainsCode("00000000000000000000"));

            // 2. SHA-256 mismatch rejected
            index.Clear();
            Assert.IsFalse(index.IsLoaded);
            var badShaState = new LicensePoolState
            {
                Id = 1,
                Initiated = true,
                HashPrefix = prefix,
                TotalCodes = hashes.Length,
                ArchiveSha256 = new string('0', 64)
            };
            Assert.IsFalse(await index.TryLoadFromArchiveFileAsync(tempFile, badShaState));
            Assert.IsFalse(index.IsLoaded);

            // 3. Unsorted archive rejected (swap first two hashes without SHA check)
            var unsortedBytes = (byte[])binBytes.Clone();
            BinaryPrimitives.WriteUInt64BigEndian(unsortedBytes.AsSpan(0, 8), hashes[1]);
            BinaryPrimitives.WriteUInt64BigEndian(unsortedBytes.AsSpan(8, 8), hashes[0]);
            await File.WriteAllBytesAsync(tempFile, unsortedBytes);
            var noShaState = new LicensePoolState
            {
                Id = 1,
                Initiated = true,
                HashPrefix = prefix,
                TotalCodes = hashes.Length,
                ArchiveSha256 = string.Empty
            };
            Assert.IsFalse(await index.TryLoadFromArchiveFileAsync(tempFile, noShaState));
            Assert.IsFalse(index.IsLoaded);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }
}
