using System.Collections.Generic;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Ldap;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Novell.Directory.Ldap;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Ldap;

[TestFixture]
public sealed class LdapConfigurationTesterTests
{
    private Mock<ILdapConnection> _connection = null!;
    private Mock<ILdapSearchResults> _users = null!;
    private LdapConfigurationTester _subject = null!;
    private Dictionary<string, string> _settings = null!;

    [SetUp]
    public void SetUp()
    {
        _connection = new Mock<ILdapConnection>();
        _connection.Setup(connection => connection.Bound).Returns(true);
        _users = new Mock<ILdapSearchResults>();
        _users.Setup(results => results.HasMoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _users.Setup(results => results.NextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
            new LdapEntry("uid=alice,dc=example,dc=test", new LdapAttributeSet
            {
                new LdapAttribute("uid", "alice"),
                new LdapAttribute("entryUUID", "b0a1")
            }));
        _connection
            .Setup(connection => connection.SearchAsync(
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<string>(),
                It.IsAny<string[]>(),
                false,
                It.IsAny<LdapSearchConstraints>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(_users.Object);
        _connection
            .Setup(connection => connection.ReadAsync(
                "uid=alice,dc=example,dc=test",
                It.IsAny<string[]>(),
                It.IsAny<LdapSearchConstraints>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LdapEntry());
        _subject = new LdapConfigurationTester(
            new LdapDirectory(Mock.Of<ILdapConnectionFactory>(factory =>
                factory.Create() == _connection.Object)),
            NullLogger<LdapConfigurationTester>.Instance);
        _settings = new Dictionary<string, string>
        {
            ["host"] = "ldap.example.test",
            ["bindDn"] = "cn=reader,dc=example,dc=test",
            ["bindPassword"] = "service-password",
            ["baseDn"] = "dc=example,dc=test"
        };
    }

    [TestCase("host", "ldaps://example.test", "Enter the LDAP host as a name or address, without a scheme or port.")]
    [TestCase("port", "abc", "The LDAP port must be a number from 1 to 65535.")]
    [TestCase("port", "", "The LDAP port must be a number from 1 to 65535.")]
    [TestCase("timeoutSeconds", "0", "The LDAP timeout must be a whole number of seconds from 1 to 3600.")]
    [TestCase("baseDn", "", "Set the LDAP bind credentials, base DN, and user filter.")]
    [TestCase("idAttribute", "", "Set the login, username, and stable identity attributes.")]
    [TestCase("userFilter", "objectClass=person", "Enter each LDAP filter as one expression in parentheses.")]
    [TestCase("userFilter", "(objectClass=person", "Enter each LDAP filter as one expression in parentheses.")]
    [TestCase("adminFilter", "(a=1)(b=2)", "Enter each LDAP filter as one expression in parentheses.")]
    [TestCase("adminFilter", "(a=1))(", "Enter each LDAP filter as one expression in parentheses.")]
    public async Task TestConfigurationAsync_NamesTheSetting_WhenItsValueIsNotValid(
        string key,
        string value,
        string expectedMessage)
    {
        // Arrange
        _settings[key] = value;

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Is.EqualTo(expectedMessage));
        }
    }

    [TestCase("userFilter", "(objectClass)", "(&(objectClass)(|(uid=*)(mail=*)))")]
    [TestCase("adminFilter", "(memberOf)", "(memberOf)")]
    public async Task TestConfigurationAsync_ReportsAnInvalidFilter_WhenTheDirectoryCannotReadIt(
        string key,
        string value,
        string expectedFilter)
    {
        // Arrange
        _settings[key] = value;
        _connection
            .Setup(connection => connection.SearchAsync(
                It.IsAny<string>(),
                It.IsAny<int>(),
                expectedFilter,
                It.IsAny<string[]>(),
                false,
                It.IsAny<LdapSearchConstraints>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LdapException("Filter Error", 87, null));

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(
                result.Message,
                Is.EqualTo("An LDAP filter is not valid. Check the user filter and the role bindings."));
        }
    }

    [TestCase(
        "idAttribute",
        "objectGUID",
        true,
        "The entry uid=alice,dc=example,dc=test has no value for the attribute objectGUID. " +
        "Check the attribute name, or exclude the entry with the user filter.")]
    [TestCase(
        "usernameAttribute",
        "cn",
        true,
        "The entry uid=alice,dc=example,dc=test has no value for the attribute cn. " +
        "Check the attribute name, or exclude the entry with the user filter.")]
    [TestCase(
        "host",
        "ldap.example.test",
        false,
        "The user filter matches no entry with a login attribute below the base DN.")]
    public async Task TestConfigurationAsync_ReportsUnusableAccounts_WhenItReadsOne(
        string key,
        string value,
        bool findsAnAccount,
        string expectedMessage)
    {
        // Arrange
        _settings[key] = value;
        _users.Setup(results => results.HasMoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(findsAnAccount);

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Is.EqualTo(expectedMessage));
        }
    }

    [TestCase(10)]
    [TestCase(32)]
    [TestCase(34)]
    public async Task TestConfigurationAsync_NamesTheBaseDn_WhenTheDirectoryDoesNotHaveIt(int code)
    {
        // Arrange
        _users.Setup(results => results.HasMoreAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LdapException("Failed", code, null));

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(
            result.Message,
            Is.EqualTo("The directory has no entry dc=example,dc=test, or the bind DN cannot read it."));
    }

    [TestCase(10)]
    [TestCase(32)]
    [TestCase(34)]
    public async Task TestConfigurationAsync_NamesTheRoleSearchBase_WhenTheDirectoryDoesNotHaveIt(int code)
    {
        // Arrange
        _settings["roleBaseDn"] = "ou=groups,dc=other,dc=test";
        _connection
            .Setup(connection => connection.ReadAsync(
                "ou=groups,dc=other,dc=test",
                It.IsAny<string[]>(),
                It.IsAny<LdapSearchConstraints>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LdapException("Failed", code, null));

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(
            result.Message,
            Is.EqualTo("The directory has no entry ou=groups,dc=other,dc=test, or the bind DN cannot read it."));
    }

    [TestCase("", true, "Encrypted LDAP connection, service account bind, base DN lookup, and filters succeeded.")]
    [TestCase(
        "ou=groups,dc=example,dc=test",
        false,
        "The directory has no entry ou=groups,dc=example,dc=test, or the bind DN cannot read it.")]
    public async Task TestConfigurationAsync_NeedsOnlyTheRoleSearchBase_WhenTheBindDnCannotReadBaseEntries(
        string roleBaseDn,
        bool expectedSuccess,
        string expectedMessage)
    {
        // Arrange
        _settings["roleBaseDn"] = roleBaseDn;

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.EqualTo(expectedSuccess));
            Assert.That(result.Message, Is.EqualTo(expectedMessage));
        }
    }

    [Test]
    public async Task TestConfigurationAsync_ChecksAnAccountThatCanSignIn_WhenItReadsOne()
    {
        // Arrange
        _settings["loginAttributes"] = "mail, userPrincipalName";

        // Act
        await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        _connection.Verify(
            connection => connection.SearchAsync(
                "dc=example,dc=test",
                LdapConnection.ScopeSub,
                "(&(objectClass=person)(|(mail=*)(userPrincipalName=*)))",
                It.IsAny<string[]>(),
                false,
                It.IsAny<LdapSearchConstraints>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task TestConfigurationAsync_ChecksRoleFiltersOnTheAccount_WhenThereIsNoRoleSearchBase()
    {
        // Arrange
        _settings["adminFilter"] = "(title=admin)";
        _connection
            .Setup(connection => connection.SearchAsync(
                "uid=alice,dc=example,dc=test",
                LdapConnection.ScopeBase,
                "(title=admin)",
                It.IsAny<string[]>(),
                false,
                It.IsAny<LdapSearchConstraints>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LdapException("Inappropriate Matching", 18, null));

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(
            result.Message,
            Is.EqualTo("The directory refused the request. See the server log for details."));
    }

    [Test]
    public async Task TestConfigurationAsync_NamesTheBaseDn_WhenTheDirectoryRefusesItWithoutAMessage()
    {
        // Arrange
        _users.Setup(results => results.HasMoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _connection
            .Setup(connection => connection.ReadAsync(
                "dc=example,dc=test",
                It.IsAny<string[]>(),
                It.IsAny<LdapSearchConstraints>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LdapReferralException("Referral", LdapException.Referral, null));

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(
            result.Message,
            Is.EqualTo("The directory has no entry dc=example,dc=test, or the bind DN cannot read it."));
    }

    [Test]
    public async Task TestConfigurationAsync_Succeeds_WhenAnAccountHasEveryAttribute()
    {
        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(result.Success, Is.True);
    }

    [TestCase(32, "The directory rejected the bind DN or the bind password.")]
    [TestCase(34, "The directory rejected the bind DN or the bind password.")]
    [TestCase(48, "The directory rejected the bind DN or the bind password. See the server log for details.")]
    [TestCase(49, "The directory rejected the bind DN or the bind password. See the server log for details.")]
    [TestCase(
        85,
        "The directory did not answer. Check the host, the timeout, and that the port is the LDAPS port.")]
    [TestCase(
        91,
        "The directory did not answer. Check the host, the timeout, and that the port is the LDAPS port.")]
    [TestCase(53, "The directory refused the request. See the server log for details.")]
    public async Task TestConfigurationAsync_ExplainsTheFailure_WhenTheDirectoryReturnsACode(
        int code,
        string expectedMessage)
    {
        // Arrange
        _connection
            .Setup(connection => connection.BindAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<LdapConstraints>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LdapException("Failed", code, null));

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(result.Message, Is.EqualTo(expectedMessage));
    }

    [Test]
    public async Task TestConfigurationAsync_NamesThePortAndTheCertificate_WhenEncryptionFails()
    {
        // Arrange
        _connection
            .Setup(connection => connection.ConnectAsync(
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AuthenticationException("The remote certificate is invalid."));

        // Act
        var result = await _subject.TestConfigurationAsync(_settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(
            result.Message,
            Is.EqualTo(
                "The encrypted connection failed. Check that the port is the LDAPS port, and that the certificate is " +
                "trusted and valid for this host name."));
    }
}
