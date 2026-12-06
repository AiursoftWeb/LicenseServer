using Aiursoft.LicenseServer.Services.Commerce;

namespace Aiursoft.LicenseServer.Tests;

[TestClass]
public class PaddleSignatureVerifierTests
{
    private const string TestSecret = "pdl_ntfset_test_secret_key_for_unit_tests_only";
    private readonly PaddleSignatureVerifier _verifier = new();

    [TestMethod]
    public void ValidSignature_ShouldPass()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var ts = now.ToUnixTimeSeconds();
        const string body = "{\"event_id\":\"evt_123\",\"event_type\":\"transaction.paid\"}";
        var header = PaddleSignatureVerifier.ComputeSignatureHeader(body, TestSecret, ts);

        var result = _verifier.Verify(header, body, TestSecret, now);
        Assert.IsTrue(result.IsValid, result.ErrorReason);
        Assert.AreEqual(ts, result.Timestamp);
    }

    [TestMethod]
    public void KeyRotationMultipleH1Signatures_ShouldPassWhenAnyMatches()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var ts = now.ToUnixTimeSeconds();
        const string body = "{\"event_id\":\"evt_rot\"}";
        var validHeader = PaddleSignatureVerifier.ComputeSignatureHeader(body, TestSecret, ts);
        var validH1 = validHeader.Split("h1=")[1];
        var combinedHeader = $"ts={ts};h1=0000000000000000000000000000000000000000000000000000000000000000;h1={validH1}";

        var result = _verifier.Verify(combinedHeader, body, TestSecret, now);
        Assert.IsTrue(result.IsValid, result.ErrorReason);
    }

    [TestMethod]
    public void TamperedBody_ShouldFail()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var ts = now.ToUnixTimeSeconds();
        var header = PaddleSignatureVerifier.ComputeSignatureHeader("{\"amount\":\"2900\"}", TestSecret, ts);

        var result = _verifier.Verify(header, "{\"amount\":\"100\"}", TestSecret, now);
        Assert.IsFalse(result.IsValid);
    }

    [TestMethod]
    public void ExpiredTimestamp_ShouldRejectReplay()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 10, 0, TimeSpan.Zero);
        var staleTs = now.AddMinutes(-6).ToUnixTimeSeconds();
        const string body = "{\"event_id\":\"evt_old\"}";
        var header = PaddleSignatureVerifier.ComputeSignatureHeader(body, TestSecret, staleTs);

        var result = _verifier.Verify(header, body, TestSecret, now);
        Assert.IsFalse(result.IsValid);
        Assert.Contains("replay", result.ErrorReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public void OutOfRangeUnixTimestamp_ShouldFailGracefullyWithoutThrowing()
    {
        var now = new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
        var tooLarge = _verifier.Verify("ts=99999999999999999;h1=abcd", "{}", TestSecret, now);
        var tooSmall = _verifier.Verify("ts=-99999999999999999;h1=abcd", "{}", TestSecret, now);

        Assert.IsFalse(tooLarge.IsValid);
        Assert.IsFalse(tooSmall.IsValid);
    }

    [TestMethod]
    public void MissingOrMalformedHeaders_ShouldFail()
    {
        var now = DateTimeOffset.UtcNow;
        Assert.IsFalse(_verifier.Verify(null, "{}", TestSecret, now).IsValid);
        Assert.IsFalse(_verifier.Verify("", "{}", TestSecret, now).IsValid);
        Assert.IsFalse(_verifier.Verify("ts=12345", "{}", TestSecret, now).IsValid);
        Assert.IsFalse(_verifier.Verify("h1=abcd", "{}", TestSecret, now).IsValid);
        Assert.IsFalse(_verifier.Verify("ts=12345;h1=abcd", "{}", "", now).IsValid);
    }

    [TestMethod]
    public void CurrencyFormatter_ShouldFormatExactMinorUnits()
    {
        Assert.AreEqual("$29.00 USD", CurrencyFormatter.FormatMinorAmount(2900, "USD"));
        Assert.AreEqual("€24.50 EUR", CurrencyFormatter.FormatMinorAmount(2450, "EUR"));
        Assert.AreEqual("¥4,500 JPY", CurrencyFormatter.FormatMinorAmount(4500, "JPY"));
        Assert.AreEqual("HK$228.00 HKD", CurrencyFormatter.FormatMinorAmount(22800, "hkd"));
        Assert.AreEqual("12.34 AUD", CurrencyFormatter.FormatMinorAmount(1234, "AUD"));
    }
}
