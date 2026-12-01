using System.Security.Cryptography;
using System.Text;

namespace REM.Services;

public static class PasswordHasher
{
    public const int Pbkdf2Iterations = 120_000; // bump here if hardware gets fast enough to brute short PINs
    private const int SaltSizeBytes = 16;
    private const int DerivedKeyBytes = 32;
    private const string Pbkdf2Prefix = "pbkdf2-sha256$";

    public static (string SaltBase64, string HashBase64) HashPassword(string password)
    {
        var saltBytes = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            var derived = Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                saltBytes,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                DerivedKeyBytes);
            var formatted = $"{Pbkdf2Prefix}{Pbkdf2Iterations}${Convert.ToBase64String(derived)}";
            return (Convert.ToBase64String(saltBytes), formatted);
        }
        finally
        {
            Array.Clear(passwordBytes);
        }
    }

    public static bool VerifyPassword(string password, string saltBase64, string hashBase64)
    {
        if (string.IsNullOrEmpty(saltBase64) || string.IsNullOrEmpty(hashBase64))
        {
            return false;
        }

        byte[] saltBytes;
        try
        {
            saltBytes = Convert.FromBase64String(saltBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        if (hashBase64.StartsWith(Pbkdf2Prefix, StringComparison.Ordinal))
        {
            var remainder = hashBase64[Pbkdf2Prefix.Length..];
            var sep = remainder.IndexOf('$');
            if (sep <= 0 ||
                !int.TryParse(remainder[..sep], out var iterations) ||
                iterations < 10_000 ||
                iterations > 2_000_000)
            {
                return false;
            }

            byte[] expectedDerived;
            try
            {
                expectedDerived = Convert.FromBase64String(remainder[(sep + 1)..]);
            }
            catch (FormatException)
            {
                return false;
            }

            var passwordBytes = Encoding.UTF8.GetBytes(password);
            try
            {
                var actualDerived = Rfc2898DeriveBytes.Pbkdf2(
                    passwordBytes,
                    saltBytes,
                    iterations,
                    HashAlgorithmName.SHA256,
                    expectedDerived.Length);
                return CryptographicOperations.FixedTimeEquals(actualDerived, expectedDerived);
            }
            finally
            {
                Array.Clear(passwordBytes);
            }
        }

        byte[] expectedLegacyHash;
        try
        {
            expectedLegacyHash = Convert.FromBase64String(hashBase64);
        }
        catch (FormatException)
        {
            return false;
        }

        var actualLegacyHash = ComputeLegacySaltedSha256(saltBytes, password);
        return CryptographicOperations.FixedTimeEquals(actualLegacyHash, expectedLegacyHash);
    }

    public static bool NeedsUpgrade(string? hashBase64)
    {
        if (string.IsNullOrEmpty(hashBase64) || !hashBase64.StartsWith(Pbkdf2Prefix, StringComparison.Ordinal))
        {
            return true;
        }

        var remainder = hashBase64[Pbkdf2Prefix.Length..];
        var sep = remainder.IndexOf('$');
        return sep <= 0 || !int.TryParse(remainder[..sep], out var iterations) || iterations < Pbkdf2Iterations;
    }

    internal static byte[] ComputeLegacySaltedSha256(byte[] saltBytes, string password)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        var combined = new byte[saltBytes.Length + passwordBytes.Length];
        try
        {
            Buffer.BlockCopy(saltBytes, 0, combined, 0, saltBytes.Length);
            Buffer.BlockCopy(passwordBytes, 0, combined, saltBytes.Length, passwordBytes.Length);
            return SHA256.HashData(combined);
        }
        finally
        {
            Array.Clear(passwordBytes);
            Array.Clear(combined);
        }
    }
}
