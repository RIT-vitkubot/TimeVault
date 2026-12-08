using System.Security.Cryptography;
using System.Text;

namespace TimeVault.Core.Security;

public sealed class WrongPasswordException() : CryptographicException("Špatné heslo k šifrované záloze.");

/// <summary>Key material stored (unencrypted, but useless without the password) in the repository marker.</summary>
public sealed class EncryptionHeader
{
    public string Algorithm { get; set; } = "AES-256-GCM";
    public string Kdf { get; set; } = "PBKDF2-SHA256";
    public int Iterations { get; set; } = 600_000;
    public string Salt { get; set; } = "";
    /// <summary>nonce(12) + AES-GCM(master key 64 B) + tag(16), base64.</summary>
    public string WrappedKey { get; set; } = "";
}

/// <summary>
/// Repository encryption. A random 64-byte master key (32 B AES key + 32 B HMAC key) is wrapped with a key derived from
/// the password (PBKDF2-SHA256). Chunk ids are HMAC-SHA256 so the stored names don't reveal file contents.
/// Every blob is AES-256-GCM with a random nonce: nonce(12) | ciphertext | tag(16).
/// </summary>
public sealed class RepoCrypto
{
    private const int NonceSize = 12, TagSize = 16;
    private readonly byte[] _encKey;
    private readonly byte[] _macKey;

    private RepoCrypto(byte[] master)
    {
        _encKey = master[..32];
        _macKey = master[32..64];
    }

    public static (RepoCrypto Crypto, EncryptionHeader Header) Create(string password, int iterations = 600_000)
    {
        var master = RandomNumberGenerator.GetBytes(64);
        return (new RepoCrypto(master), Wrap(master, password, iterations));
    }

    public static RepoCrypto Open(EncryptionHeader header, string password) => new(UnwrapMaster(header, password));

    public static byte[] UnwrapMaster(EncryptionHeader header, string password)
    {
        var kek = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password ?? ""), Convert.FromBase64String(header.Salt),
            header.Iterations, HashAlgorithmName.SHA256, 32);
        try { return Unseal(kek, Convert.FromBase64String(header.WrappedKey)); }
        catch (CryptographicException) { throw new WrongPasswordException(); }
    }

    public static EncryptionHeader Wrap(byte[] master, string password, int iterations = 600_000)
    {
        if (string.IsNullOrEmpty(password)) throw new ArgumentException("Heslo nesmí být prázdné.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var kek = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);
        return new EncryptionHeader { Iterations = iterations, Salt = Convert.ToBase64String(salt), WrappedKey = Convert.ToBase64String(Seal(kek, master)) };
    }

    public string ChunkId(ReadOnlySpan<byte> data) => Convert.ToHexString(HMACSHA256.HashData(_macKey, data)).ToLowerInvariant();

    public byte[] Encrypt(ReadOnlySpan<byte> plain) => Seal(_encKey, plain);

    public byte[] Decrypt(ReadOnlySpan<byte> sealedData)
    {
        try { return Unseal(_encKey, sealedData); }
        catch (CryptographicException) { throw new InvalidDataException("Data se nepodařilo dešifrovat – jsou poškozená nebo podvržená."); }
    }

    private static byte[] Seal(byte[] key, ReadOnlySpan<byte> plain)
    {
        var output = new byte[NonceSize + plain.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plain, output.AsSpan(NonceSize, plain.Length), output.AsSpan(NonceSize + plain.Length, TagSize));
        return output;
    }

    private static byte[] Unseal(byte[] key, ReadOnlySpan<byte> data)
    {
        if (data.Length < NonceSize + TagSize) throw new CryptographicException("too short");
        var plain = new byte[data.Length - NonceSize - TagSize];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Decrypt(data[..NonceSize], data.Slice(NonceSize, plain.Length), data[^TagSize..], plain);
        return plain;
    }
}
