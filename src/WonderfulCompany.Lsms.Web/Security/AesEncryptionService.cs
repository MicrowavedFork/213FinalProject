using System.Security.Cryptography;
using System.Text;

namespace WonderfulCompany.Lsms.Web.Security;

public interface IEncryptionService
{
    string Encrypt(string plaintext);
    string Decrypt(string ciphertext);
    string ComputeDeterministicHash(string normalizedValue);
}

/// <summary>
/// Provides AES-256-GCM authenticated encryption at rest for sensitive PII and banking/payment tokens (NFR-S1).
/// </summary>
public sealed class AesEncryptionService : IEncryptionService
{
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly byte[] _aesKey;
    private readonly byte[] _hmacKey;

    public AesEncryptionService(IConfiguration configuration)
    {
        var configuredSecret = configuration["Security:Aes256Key"];
        if (string.IsNullOrWhiteSpace(configuredSecret))
        {
            // Deterministic development default key (override via Security:Aes256Key in production)
            configuredSecret = "WonderfulCompany-LSMS-Dev-AES256-Master-Secret-Key-2026!";
        }

        _aesKey = SHA256.HashData(Encoding.UTF8.GetBytes("AES256:" + configuredSecret));
        _hmacKey = SHA256.HashData(Encoding.UTF8.GetBytes("HMAC256:" + configuredSecret));
    }

    public string Encrypt(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
        {
            return string.Empty;
        }

        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipherBytes = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using var aesGcm = new AesGcm(_aesKey, TagSize);
        aesGcm.Encrypt(nonce, plainBytes, cipherBytes, tag);

        var payload = new byte[NonceSize + TagSize + cipherBytes.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, payload, NonceSize, TagSize);
        Buffer.BlockCopy(cipherBytes, 0, payload, NonceSize + TagSize, cipherBytes.Length);

        return "v1:" + Convert.ToBase64String(payload);
    }

    public string Decrypt(string ciphertext)
    {
        if (string.IsNullOrEmpty(ciphertext))
        {
            return string.Empty;
        }

        if (!ciphertext.StartsWith("v1:", StringComparison.Ordinal))
        {
            throw new CryptographicException("Unsupported ciphertext format.");
        }

        var payload = Convert.FromBase64String(ciphertext[3..]);
        if (payload.Length < NonceSize + TagSize)
        {
            throw new CryptographicException("Invalid ciphertext payload length.");
        }

        var nonce = payload[..NonceSize];
        var tag = payload[NonceSize..(NonceSize + TagSize)];
        var cipherBytes = payload[(NonceSize + TagSize)..];
        var plainBytes = new byte[cipherBytes.Length];

        using var aesGcm = new AesGcm(_aesKey, TagSize);
        aesGcm.Decrypt(nonce, cipherBytes, tag, plainBytes);

        return Encoding.UTF8.GetString(plainBytes);
    }

    public string ComputeDeterministicHash(string normalizedValue)
    {
        using var hmac = new HMACSHA256(_hmacKey);
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(normalizedValue.Trim().ToUpperInvariant()));
        return Convert.ToHexString(hash);
    }
}
