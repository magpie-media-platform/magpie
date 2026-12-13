using System.Threading;
using System.Threading.Tasks;

namespace Magpie.Extensions.Ldap;

internal interface ILdapDirectory
{
    Task<LdapIdentity?> AuthenticateAsync(
        LdapSettings settings,
        string username,
        string password,
        CancellationToken cancellationToken);

    Task<string?> FindProblemAsync(LdapSettings settings, CancellationToken cancellationToken);
}
