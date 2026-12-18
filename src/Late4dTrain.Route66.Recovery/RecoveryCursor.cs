using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Late4dTrain.Route66.Recovery;

// A physical page can contain only stale or damaged entries. Protect the position even
// when no visible item can supply a cursor. Never trust a cursor as an access grant.
internal static class RecoveryCursor
{
    private static readonly byte[] ProcessKey = CreateKey();

    private static byte[] CreateKey()
    {
        var key = new byte[32];
        RandomNumberGenerator.Fill(key);
        return key;
    }

    // Separate encryption and authentication keys per owner, endpoint, binding and public alias.
    private static byte[] Derive(byte[]? key, string purpose, string scope)
    {
        using var mac = new HMACSHA256(key ?? ProcessKey);
        return mac.ComputeHash(Encoding.UTF8.GetBytes(purpose + scope));
    }

    public static string Protect(byte[]? key, string scope, string position)
    {
        var clear = new byte[32];
        for (var i = 0; i < clear.Length; i++)
            clear[i] = byte.Parse(position.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        using var aes = Aes.Create();
        aes.Key = Derive(key, "encrypt", scope);
        using var encryptor = aes.CreateEncryptor();
        using var mac = new HMACSHA256(Derive(key, "sign", scope));
        // 16-byte IV, 48 bytes of padded ciphertext, 32-byte tag. Exactly 128 URL-safe characters.
        var data = new byte[96];
        aes.IV.CopyTo(data, 0);
        encryptor.TransformFinalBlock(clear, 0, clear.Length).CopyTo(data, 16);
        mac.ComputeHash(data, 0, 64).CopyTo(data, 64);
        return Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_');
    }

    public static string Unprotect(byte[]? key, string scope, string after)
    {
        if (after.Length != 128 || !after.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z' or '-' or '_'))
            throw Invalid();
        var data = Convert.FromBase64String(after.Replace('-', '+').Replace('_', '/'));
        using var mac = new HMACSHA256(Derive(key, "sign", scope));
        if (!CryptographicOperations.FixedTimeEquals(mac.ComputeHash(data, 0, 64), data.AsSpan(64))) throw Invalid();
        using var aes = Aes.Create();
        aes.Key = Derive(key, "encrypt", scope);
        aes.IV = data.AsSpan(0, 16).ToArray();
        using var decryptor = aes.CreateDecryptor();
        return BitConverter.ToString(decryptor.TransformFinalBlock(data, 16, 48)).Replace("-", string.Empty);

        static ArgumentException Invalid() => new("Invalid quarantine cursor.", nameof(after));
    }
}
