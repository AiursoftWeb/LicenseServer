using System.Security.Cryptography;
using System.Text;
using Aiursoft.Scanner.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Newtonsoft.Json;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Aiursoft.LicenseServer.Services.Licensing;

public record SignedLicensePayload(
    [property: JsonProperty("schema_version")] int SchemaVersion,
    [property: JsonProperty("key_id")] string KeyId,
    [property: JsonProperty("product_edition")] string ProductEdition,
    [property: JsonProperty("license_id")] int LicenseId,
    [property: JsonProperty("license_code_suffix")] string LicenseCodeSuffix,
    [property: JsonProperty("board_model_hash")] string BoardModelHash,
    [property: JsonProperty("hw_fingerprint_hash")] string HwFingerprintHash,
    [property: JsonProperty("activated_at")] string ActivatedAt,
    [property: JsonProperty("expires_at", NullValueHandling = NullValueHandling.Ignore)] string? ExpiresAt = null,
    [property: JsonProperty("license_type", NullValueHandling = NullValueHandling.Ignore)] string? LicenseType = null);

public record SignedLicenseEnvelope(
    [property: JsonProperty("payload")] string Payload,
    [property: JsonProperty("signature")] string Signature);

public class LicenseSigningService(IDataProtectionProvider dataProtectionProvider) : ISingletonDependency
{
    private const string ProtectedPrefix = "protected:ed25519:v1:";
    private readonly IDataProtector _protector = dataProtectionProvider.CreateProtector("LicenseServer/Ed25519SigningKey/v1");

    public (string publicKeyBase64, string protectedPrivateKey) GenerateKeyPair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var keyPair = generator.GenerateKeyPair();
        var privateKey = (Ed25519PrivateKeyParameters)keyPair.Private;
        var publicKey = (Ed25519PublicKeyParameters)keyPair.Public;

        var privateKeyBase64 = Convert.ToBase64String(privateKey.GetEncoded());
        var publicKeyBase64 = Convert.ToBase64String(publicKey.GetEncoded());
        var protectedPrivateKey = ProtectedPrefix + _protector.Protect(privateKeyBase64);
        return (publicKeyBase64, protectedPrivateKey);
    }

    public string SignData(byte[] data, string protectedPrivateKey)
    {
        var rawPrivateKey = UnprotectPrivateKey(protectedPrivateKey);
        var privateKeyParams = new Ed25519PrivateKeyParameters(rawPrivateKey, 0);
        var signer = new Ed25519Signer();
        signer.Init(true, privateKeyParams);
        signer.BlockUpdate(data, 0, data.Length);
        var signature = signer.GenerateSignature();
        return Convert.ToBase64String(signature);
    }

    public bool VerifyData(byte[] data, string signatureBase64, string publicKeyBase64)
    {
        try
        {
            var signature = Convert.FromBase64String(signatureBase64);
            var publicKeyBytes = Convert.FromBase64String(publicKeyBase64);
            var publicKeyParams = new Ed25519PublicKeyParameters(publicKeyBytes, 0);
            var verifier = new Ed25519Signer();
            verifier.Init(false, publicKeyParams);
            verifier.BlockUpdate(data, 0, data.Length);
            return verifier.VerifySignature(signature);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public SignedLicenseEnvelope SignLicensePayload(SignedLicensePayload payload, string protectedPrivateKey)
    {
        var json = JsonConvert.SerializeObject(payload, Formatting.None);
        var payloadBytes = Encoding.UTF8.GetBytes(json);
        var payloadBase64 = Convert.ToBase64String(payloadBytes);
        var signatureBase64 = SignData(payloadBytes, protectedPrivateKey);
        return new SignedLicenseEnvelope(payloadBase64, signatureBase64);
    }

    public (bool isValid, SignedLicensePayload? payload) VerifyLicenseEnvelope(
        string payloadBase64,
        string signatureBase64,
        string publicKeyBase64)
    {
        try
        {
            var payloadBytes = Convert.FromBase64String(payloadBase64);
            if (!VerifyData(payloadBytes, signatureBase64, publicKeyBase64))
            {
                return (false, null);
            }

            var json = Encoding.UTF8.GetString(payloadBytes);
            var payload = JsonConvert.DeserializeObject<SignedLicensePayload>(json);
            return payload != null ? (true, payload) : (false, null);
        }
        catch (FormatException)
        {
            return (false, null);
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    private byte[] UnprotectPrivateKey(string stored)
    {
        var rawBase64 = stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal)
            ? _protector.Unprotect(stored[ProtectedPrefix.Length..])
            : stored;
        var bytes = Convert.FromBase64String(rawBase64);
        if (bytes.Length != Ed25519PrivateKeyParameters.KeySize)
        {
            throw new CryptographicException("Invalid Ed25519 private key length.");
        }

        return bytes;
    }
}
