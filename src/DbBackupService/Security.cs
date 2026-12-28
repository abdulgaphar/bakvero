using System.Security.Cryptography;
using System.Text;

namespace DbBackup;

/// <summary>Protects settings at rest: DPAPI (machine scope) on Windows, an AES key file elsewhere (development only).</summary>
public class Protector
{
    readonly byte[]? _key;
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DbBackupService.v1");

    public Protector(string dataDir)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(dataDir, "dev.key");
        if (!File.Exists(path))
        {
            File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(32));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        _key = File.ReadAllBytes(path);
    }

    public byte[] Protect(string text)
    {
        var plain = Encoding.UTF8.GetBytes(text);
        if (OperatingSystem.IsWindows()) return ProtectedData.Protect(plain, Entropy, DataProtectionScope.LocalMachine);
        var result = new byte[12 + plain.Length + 16];
        RandomNumberGenerator.Fill(result.AsSpan(0, 12));
        using var aes = new AesGcm(_key!, 16);
        aes.Encrypt(result.AsSpan(0, 12), plain, result.AsSpan(12, plain.Length), result.AsSpan(12 + plain.Length));
        return result;
    }

    public string Unprotect(byte[] data)
    {
        if (OperatingSystem.IsWindows()) return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.LocalMachine));
        var plain = new byte[data.Length - 28];
        using var aes = new AesGcm(_key!, 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(12, plain.Length), data.AsSpan(12 + plain.Length), plain);
        return Encoding.UTF8.GetString(plain);
    }
}

public static class Passwords
{
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        return Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(Derive(password, salt));
    }
    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split(':');
        return parts.Length == 2 && CryptographicOperations.FixedTimeEquals(
            Derive(password, Convert.FromBase64String(parts[0])), Convert.FromBase64String(parts[1]));
    }
    static byte[] Derive(string p, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(p, salt, 600_000, HashAlgorithmName.SHA256, 32);
    public static string NewToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
}

/// <summary>
/// Backup file encryption: AES-256-GCM over 1 MiB chunks, key from PBKDF2-SHA256.
/// Layout: "DBBKAES1" | salt(16) | iterations(int32 LE) | nonce prefix(7) | chunks of ciphertext + tag(16).
/// Chunk nonce: prefix(7) | chunk index(uint32 BE) | last-chunk flag(1). The header is authenticated with every chunk.
/// The flag and index make truncated, reordered or altered files fail to decrypt.
/// </summary>
public static class FileCrypto
{
    static readonly byte[] Magic = "DBBKAES1"u8.ToArray();
    const int ChunkSize = 1 << 20, HeaderSize = 8 + 16 + 4 + 7, Iterations = 600_000;

    public static async Task Encrypt(string source, string target, string password, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        Magic.CopyTo(header, 0);
        RandomNumberGenerator.Fill(header.AsSpan(8, 16));
        BitConverter.TryWriteBytes(header.AsSpan(24, 4), Iterations);
        RandomNumberGenerator.Fill(header.AsSpan(28, 7));
        using var aes = CreateAes(password, header);
        await using var input = File.OpenRead(source);
        await using var output = File.Create(target);
        await output.WriteAsync(header, ct);
        var plain = new byte[ChunkSize]; var cipher = new byte[ChunkSize]; var tag = new byte[16];
        long remaining = input.Length;
        for (uint i = 0; ; i++)
        {
            int n = (int)Math.Min(ChunkSize, remaining);
            await input.ReadExactlyAsync(plain.AsMemory(0, n), ct);
            remaining -= n;
            aes.Encrypt(Nonce(header, i, remaining == 0), plain.AsSpan(0, n), cipher.AsSpan(0, n), tag, header);
            await output.WriteAsync(cipher.AsMemory(0, n), ct);
            await output.WriteAsync(tag, ct);
            if (remaining == 0) break;
        }
    }

    public static async Task Decrypt(string source, string target, string password, CancellationToken ct)
    {
        await using var input = File.OpenRead(source);
        var header = new byte[HeaderSize];
        if (input.Length < HeaderSize + 16) throw new UserError("The encrypted backup file is incomplete.");
        await input.ReadExactlyAsync(header, ct);
        if (!header.AsSpan(0, 8).SequenceEqual(Magic)) throw new UserError("This is not an encrypted backup file from this service.");
        using var aes = CreateAes(password, header);
        try
        {
            await using var output = File.Create(target);
            var buffer = new byte[ChunkSize + 16]; var plain = new byte[ChunkSize];
            long remaining = input.Length - HeaderSize;
            for (uint i = 0; remaining > 0; i++)
            {
                int n = (int)Math.Min(buffer.Length, remaining);
                if (n < 16) throw new CryptographicException();
                await input.ReadExactlyAsync(buffer.AsMemory(0, n), ct);
                remaining -= n;
                aes.Decrypt(Nonce(header, i, remaining == 0), buffer.AsSpan(0, n - 16), buffer.AsSpan(n - 16, 16), plain.AsSpan(0, n - 16), header);
                await output.WriteAsync(plain.AsMemory(0, n - 16), ct);
            }
        }
        catch (CryptographicException)
        {
            File.Delete(target);
            throw new UserError("Decryption failed: the password is wrong or the backup file is damaged.");
        }
    }

    static AesGcm CreateAes(string password, byte[] header)
    {
        int iterations = BitConverter.ToInt32(header, 24);
        if (iterations is < 1 or > 10_000_000) throw new UserError("The encrypted backup file has a damaged header.");
        return new AesGcm(Rfc2898DeriveBytes.Pbkdf2(password, header.AsSpan(8, 16), iterations, HashAlgorithmName.SHA256, 32), 16);
    }

    static byte[] Nonce(byte[] header, uint index, bool last)
    {
        var nonce = new byte[12];
        header.AsSpan(28, 7).CopyTo(nonce);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(nonce.AsSpan(7, 4), index);
        nonce[11] = last ? (byte)1 : (byte)0;
        return nonce;
    }

    public static async Task<string> Sha256(string path, CancellationToken ct)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
    }
}
