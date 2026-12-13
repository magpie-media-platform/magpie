using Novell.Directory.Ldap;

namespace Magpie.Extensions.Ldap;

internal sealed class LdapConnectionFactory : ILdapConnectionFactory
{
    public ILdapConnection Create()
    {
        return new LdapConnection { SecureSocketLayer = true };
    }
}
