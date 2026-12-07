using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace DocuLife.Sync.Auth;

public sealed class DpapiTokenProtector : ITokenProtector
{
    public byte[] Protect(byte[] plain)
    {
        ArgumentNullException.ThrowIfNull(plain);

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI token protection is only supported on Windows.");
        }

        return ProtectWindows(plain);
    }

    public byte[] Unprotect(byte[] cipher)
    {
        ArgumentNullException.ThrowIfNull(cipher);

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI token unprotection is only supported on Windows.");
        }

        return UnprotectWindows(cipher);
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(byte[] plain) =>
        ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(byte[] cipher) =>
        ProtectedData.Unprotect(cipher, optionalEntropy: null, DataProtectionScope.CurrentUser);
}
