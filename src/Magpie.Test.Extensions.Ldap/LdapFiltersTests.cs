using System.Collections.Generic;

using Magpie.Extensions.Ldap;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Ldap;

[TestFixture]
public sealed class LdapFiltersTests
{
    [TestCase("alice", "alice")]
    [TestCase("a*)(uid=*)", @"a\2a\29\28uid=\2a\29")]
    [TestCase("a\\b\0c", @"a\5cb\00c")]
    public void Escape_EscapesFilterValues_WhenInputContainsSpecialCharacters(string input, string expected)
    {
        // Arrange
        // Act
        var result = LdapFilters.Escape(input);

        // Assert
        Assert.That(result, Is.EqualTo(expected));
    }

    [Test]
    public void User_PreservesExtensibleMatchingRule_WhenAdNestedMembershipIsConfigured()
    {
        // Arrange
        var settings = LdapSettings.Parse(new Dictionary<string, string>
        {
            ["userFilter"] = "(memberOf:1.2.840.113556.1.4.1941:=CN=Readers,DC=example,DC=test)",
            ["loginAttributes"] = "sAMAccountName,userPrincipalName"
        });

        // Act
        var result = LdapFilters.User(settings, "alice");

        // Assert
        Assert.That(result, Is.EqualTo(
            "(&(memberOf:1.2.840.113556.1.4.1941:=CN=Readers,DC=example,DC=test)" +
            "(|(sAMAccountName=alice)(userPrincipalName=alice)))"));
    }

    [Test]
    public void Role_EscapesResolvedIdentity_WhenGroupQueryUsesPlaceholders()
    {
        // Arrange
        const string filter = "(&(member={dn})(description={username}))";

        // Act
        var result = LdapFilters.Role(filter, "alice*", @"CN=Alice\, Example,DC=example,DC=test");

        // Assert
        Assert.That(result, Is.EqualTo(
            @"(&(member=CN=Alice\5c, Example,DC=example,DC=test)(description=alice\2a))"));
    }
}
