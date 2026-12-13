using Novell.Directory.Ldap;

namespace Magpie.Extensions.Ldap;

internal interface ILdapConnectionFactory
{
    ILdapConnection Create();
}
