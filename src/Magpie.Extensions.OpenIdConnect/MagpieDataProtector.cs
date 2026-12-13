using System;
using System.Security.Cryptography;
using System.Text;

using Microsoft.AspNetCore.DataProtection;

using MagpieProtectionProvider = Magpie.Sdk.Security.IDataProtectionProvider;

namespace Magpie.Extensions.OpenIdConnect;

internal sealed class MagpieDataProtector(MagpieProtectionProvider protector, string purpose) : IDataProtector
{
    private readonly string _prefix = purpose + "\n";

    public IDataProtector CreateProtector(string childPurpose)
    {
        return new MagpieDataProtector(protector, _prefix + childPurpose);
    }

    public byte[] Protect(byte[] plaintext)
    {
        return Encoding.UTF8.GetBytes(protector.Protect(_prefix + Convert.ToBase64String(plaintext)));
    }

    public byte[] Unprotect(byte[] protectedData)
    {
        var value = protector.Unprotect(Encoding.UTF8.GetString(protectedData));
        if (!value.StartsWith(_prefix, StringComparison.Ordinal) || value.IndexOf('\n', _prefix.Length) >= 0)
        {
            throw new CryptographicException("The protected data has a different purpose.");
        }

        return Convert.FromBase64String(value[_prefix.Length..]);
    }
}
