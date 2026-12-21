using System.Security.Cryptography;

namespace OlympiadGate.Core;

public static class PinSecret
{
    private const int Iterations = 100_000;
    private const int Bytes = 32;

    public static (string Hash, string Salt) Create(string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Derive(pin, salt);
        return (Convert.ToBase64String(hash), Convert.ToBase64String(salt));
    }

    public static bool Verify(string pin, string hashBase64, string saltBase64)
    {
        if (hashBase64.Length == 0 || saltBase64.Length == 0)
            return false;

        try
        {
            var expected = Convert.FromBase64String(hashBase64);
            var actual = Derive(pin, Convert.FromBase64String(saltBase64));
            return expected.Length == actual.Length && CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static byte[] Derive(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, Iterations, HashAlgorithmName.SHA256, Bytes);
}
