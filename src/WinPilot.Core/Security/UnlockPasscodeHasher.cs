using System.Security.Cryptography;

namespace WinPilot.Core.Security;

/// <summary>
/// PBKDF2-SHA256 passcode hashing and constant-time verification for Telegram /unlock authorization.
/// </summary>
public static class UnlockPasscodeHasher
{
    private const string FormatPrefix = "pbkdf2-sha256:";
    private const int Iterations = 100_000;
    private const int SaltSizeBytes = 16;
    private const int KeySizeBytes = 32;

    public const int MinLength = 4;
    public const int MaxLength = 64;

    public static string Hash(string passcode)
    {
        string normalized = (passcode ?? string.Empty).Trim();
        if (normalized.Length < MinLength || normalized.Length > MaxLength)
        {
            throw new ArgumentException(
                $"Mã mở khóa phải dài từ {MinLength} đến {MaxLength} ký tự.",
                nameof(passcode));
        }

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(
            normalized,
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeySizeBytes);

        return $"{FormatPrefix}{Convert.ToBase64String(salt)}:{Convert.ToBase64String(key)}";
    }

    public static bool Verify(string? passcode, string? storedHash)
    {
        if (string.IsNullOrWhiteSpace(passcode) || string.IsNullOrWhiteSpace(storedHash))
        {
            return false;
        }

        string trimmedHash = storedHash.Trim();
        if (!trimmedHash.StartsWith(FormatPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string rest = trimmedHash[FormatPrefix.Length..];
        int sepIdx = rest.IndexOf(':');
        if (sepIdx <= 0 || sepIdx >= rest.Length - 1)
        {
            return false;
        }

        try
        {
            byte[] salt = Convert.FromBase64String(rest[..sepIdx]);
            byte[] expectedKey = Convert.FromBase64String(rest[(sepIdx + 1)..]);
            if (salt.Length == 0 || expectedKey.Length == 0)
            {
                return false;
            }

            byte[] actualKey = Rfc2898DeriveBytes.Pbkdf2(
                passcode.Trim(),
                salt,
                Iterations,
                HashAlgorithmName.SHA256,
                expectedKey.Length);

            return CryptographicOperations.FixedTimeEquals(actualKey, expectedKey);
        }
        catch
        {
            return false;
        }
    }
}
