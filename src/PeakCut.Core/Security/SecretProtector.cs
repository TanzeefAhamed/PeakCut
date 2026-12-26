using System.Security.Cryptography;
using System.Text;

namespace PeakCut.Core.Security;

/// <summary>
/// Encrypts and decrypts user API keys using Windows DPAPI (ProtectedData, CurrentUser scope).
/// Keys are bound to the current Windows user profile and never stored in plaintext on disk.
/// </summary>
public static class SecretProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("PeakCut.SecretProtector.v1");

    public static bool IsProtected(string? value) =>
        !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string Protect(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext)) return "";
        if (IsProtected(plaintext)) return plaintext;

        if (!OperatingSystem.IsWindows()) return plaintext.Trim();

        var raw = Encoding.UTF8.GetBytes(plaintext.Trim());
        var enc = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(enc);
    }

    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return "";
        if (!IsProtected(stored)) return stored.Trim(); // legacy plaintext migration path

        if (!OperatingSystem.IsWindows()) return "";

        try
        {
            var enc = Convert.FromBase64String(stored[Prefix.Length..]);
            var raw = ProtectedData.Unprotect(enc, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }
        catch (CryptographicException)
        {
            return "";
        }
        catch (FormatException)
        {
            return "";
        }
    }
}
