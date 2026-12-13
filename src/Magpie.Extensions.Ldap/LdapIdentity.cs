using Magpie.Models.Enums;

namespace Magpie.Extensions.Ldap;

internal sealed record LdapIdentity(string ExternalId, string Username, string? Email, Role Role);
