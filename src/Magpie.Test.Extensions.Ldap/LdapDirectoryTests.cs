using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Ldap;
using Magpie.Models.Enums;

using Moq;

using Novell.Directory.Ldap;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Ldap;

[TestFixture]
public sealed class LdapDirectoryTests
{
    private Mock<ILdapConnection> _connection = null!;
    private Mock<ILdapConnection> _userConnection = null!;
    private Mock<ILdapSearchResults> _users = null!;
    private Mock<ILdapSearchResults> _matched = null!;
    private Mock<ILdapSearchResults> _unmatched = null!;
    private Mock<ILdapConnectionFactory> _factory = null!;
    private LdapDirectory _subject = null!;
    private LdapSettings _settings = null!;

    [SetUp]
    public void SetUp()
    {
        _connection = new Mock<ILdapConnection>();
        _userConnection = new Mock<ILdapConnection>();
        _connection.Setup(connection => connection.Bound).Returns(true);
        _userConnection.Setup(connection => connection.Bound).Returns(true);
        _settings = LdapSettings.Parse(new Dictionary<string, string>
        {
            ["host"] = "ldap.example.test",
            ["bindDn"] = "cn=reader,dc=example,dc=test",
            ["bindPassword"] = "service-password",
            ["baseDn"] = "dc=example,dc=test",
            ["idAttribute"] = "objectGUID",
            ["viewerFilter"] = "(title=viewer)",
            ["requesterFilter"] = "(title=requester)",
            ["managerFilter"] = "(title=manager)",
            ["adminFilter"] = "(title=admin)"
        });
        _factory = new Mock<ILdapConnectionFactory>();
        _factory.SetupSequence(factory => factory.Create())
            .Returns(_connection.Object).Returns(_userConnection.Object);
        _subject = new LdapDirectory(_factory.Object);
        var entry = new LdapEntry("uid=alice,dc=example,dc=test", new LdapAttributeSet
        {
            new LdapAttribute("uid", "alice"),
            new LdapAttribute("mail", "alice@example.test"),
            new LdapAttribute("objectGUID", [0, 255, 17])
        });
        _connection.Setup(connection => connection.ReadAsync(
            "uid=alice,dc=example,dc=test",
            It.IsAny<string[]>(),
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(entry);
        _users = new Mock<ILdapSearchResults>();
        _users.SetupSequence(results => results.HasMoreAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true).ReturnsAsync(false);
        _users.Setup(results => results.NextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(entry);
        _unmatched = new Mock<ILdapSearchResults>();
        _matched = new Mock<ILdapSearchResults>();
        _matched.Setup(results => results.NextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(entry);
        _matched.Setup(results => results.HasMoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _connection.Setup(connection => connection.SearchAsync(
            It.IsAny<string>(),
            It.IsAny<int>(),
            It.IsAny<string>(),
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(_unmatched.Object);
        _connection.Setup(connection => connection.SearchAsync(
            "dc=example,dc=test",
            LdapConnection.ScopeSub,
            It.IsAny<string>(),
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(_users.Object);
    }

    [TestCase(false, false, false, Role.Viewer)]
    [TestCase(true, false, false, Role.Requester)]
    [TestCase(true, true, false, Role.Manager)]
    [TestCase(true, true, true, Role.Admin)]
    public async Task AuthenticateAsync_UsesHighestMatchingRole_WhenBindingsOverlap(
        bool requester,
        bool manager,
        bool admin,
        Role expected)
    {
        // Arrange
        _connection.Setup(connection => connection.SearchAsync(
            "uid=alice,dc=example,dc=test",
            LdapConnection.ScopeBase,
            "(title=requester)",
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(requester ? _matched.Object : _unmatched.Object);
        _connection.Setup(connection => connection.SearchAsync(
            "uid=alice,dc=example,dc=test",
            LdapConnection.ScopeBase,
            "(title=manager)",
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(manager ? _matched.Object : _unmatched.Object);
        _connection.Setup(connection => connection.SearchAsync(
            "uid=alice,dc=example,dc=test",
            LdapConnection.ScopeBase,
            "(title=admin)",
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(admin ? _matched.Object : _unmatched.Object);

        // Act
        var identity = await _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(identity, Is.Not.Null);
            Assert.That(identity!.Role, Is.EqualTo(expected));
            Assert.That(identity.Username, Is.EqualTo("alice"));
            Assert.That(identity.Email, Is.EqualTo("alice@example.test"));
            Assert.That(identity.ExternalId, Is.EqualTo("AP8R"));
        }
    }

    [Test]
    public async Task AuthenticateAsync_ChecksThePasswordOnItsOwnConnection_WhenTheUserIsFound()
    {
        // Act
        await _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        _factory.Verify(factory => factory.Create(), Times.Exactly(2));
        _userConnection.Verify(
            connection => connection.BindAsync(
                "uid=alice,dc=example,dc=test",
                "user-password",
                It.IsAny<LdapConstraints>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task AuthenticateAsync_RejectsAmbiguousLogin_WhenTwoDirectoryUsersMatch()
    {
        // Arrange
        _users.Setup(results => results.HasMoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(true);

        // Act
        var identity = await _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(identity, Is.Null);
        _userConnection.Verify(
            connection => connection.BindAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<LdapConstraints>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task AuthenticateAsync_IgnoresReferrals_WhenTheDirectoryReturnsThemWithTheEntries()
    {
        // Arrange
        var entry = new LdapEntry("uid=alice,dc=example,dc=test", new LdapAttributeSet
        {
            new LdapAttribute("uid", "alice"),
            new LdapAttribute("objectGUID", [0, 255, 17])
        });
        _users.SetupSequence(results => results.HasMoreAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true).ReturnsAsync(true).ReturnsAsync(false);
        _users.SetupSequence(results => results.NextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(entry).ThrowsAsync(new LdapReferralException());
        var roles = new Mock<ILdapSearchResults>();
        roles.SetupSequence(results => results.HasMoreAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true).ReturnsAsync(true).ReturnsAsync(false);
        roles.SetupSequence(results => results.NextAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LdapReferralException()).ReturnsAsync(entry);
        _connection.Setup(connection => connection.SearchAsync(
            It.IsAny<string>(),
            It.IsAny<int>(),
            "(title=manager)",
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(roles.Object);

        // Act
        var identity = await _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(identity?.Role, Is.EqualTo(Role.Manager));
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public void AuthenticateAsync_Fails_WhenABindEndsWithoutAnAnswer(bool serviceBound, bool userBound)
    {
        // Arrange
        _connection.Setup(connection => connection.Bound).Returns(serviceBound);
        _userConnection.Setup(connection => connection.Bound).Returns(userBound);

        // Act
        var authenticate = () => _subject.AuthenticateAsync(
            _settings,
            "alice",
            "user-password",
            CancellationToken.None);

        // Assert
        Assert.That(authenticate, Throws.InstanceOf<LdapException>());
    }

    [Test]
    public async Task AuthenticateAsync_ReturnsNull_WhenTheDirectoryRejectsThePassword()
    {
        // Arrange
        _userConnection
            .Setup(connection => connection.BindAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<LdapConstraints>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new LdapException("Invalid Credentials", 49, null));

        // Act
        var identity = await _subject.AuthenticateAsync(_settings, "alice", "wrong-password", CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(identity, Is.Null);
    }

    [Test]
    public void AuthenticateAsync_RejectsStaticGroupFilters_WhenRoleSearchBaseIsConfigured()
    {
        // Arrange
        _settings.RoleBaseDn = "ou=groups,dc=example,dc=test";

        // Act
        var authenticate = () => _subject.AuthenticateAsync(_settings, "alice", "password", CancellationToken.None);

        // Assert
        Assert.That(authenticate, Throws.ArgumentException);
        _factory.VerifyNoOtherCalls();
    }

    [Test]
    public async Task AuthenticateAsync_QueriesGroupSubtree_WhenRoleSearchBaseIsConfigured()
    {
        // Arrange
        _settings.RoleBaseDn = "ou=groups,dc=example,dc=test";
        _settings.ViewerFilter = string.Empty;
        _settings.RequesterFilter = string.Empty;
        _settings.ManagerFilter = string.Empty;
        _settings.AdminFilter = "(member={dn})";
        _connection.Setup(connection => connection.SearchAsync(
            "ou=groups,dc=example,dc=test",
            LdapConnection.ScopeSub,
            "(member=uid=alice,dc=example,dc=test)",
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(_matched.Object);
        _connection.Setup(connection => connection.ReadAsync(
            "ou=groups,dc=example,dc=test",
            It.IsAny<string[]>(),
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new LdapEntry());

        // Act
        var identity = await _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That(identity!.Role, Is.EqualTo(Role.Admin));
    }

    [Test]
    public void AuthenticateAsync_PropagatesRoleSearchFailure_WhenDirectoryRejectsFilter()
    {
        // Arrange
        _connection.Setup(connection => connection.SearchAsync(
            It.IsAny<string>(),
            It.IsAny<int>(),
            "(title=admin)",
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new LdapException("Filter failed", 87, null));

        // Act
        var operation = () => _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None);

        // Assert
        Assert.ThrowsAsync<LdapException>(async () => await operation().ConfigureAwait(false));
    }

    [Test]
    public void AuthenticateAsync_Fails_WhenTheConnectionClosesDuringTheRoleSearches()
    {
        // Arrange
        _connection.Setup(connection => connection.ReadAsync(
            "uid=alice,dc=example,dc=test",
            It.IsAny<string[]>(),
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ReturnsAsync((LdapEntry)null!);

        // Act
        var operation = () => _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None);

        // Assert
        Assert.ThrowsAsync<LdapException>(async () => await operation().ConfigureAwait(false));
    }

    [Test]
    public void AuthenticateAsync_Fails_WhenTheDirectoryRefusesARoleSearchWithAReferral()
    {
        // Arrange
        var refused = new Mock<ILdapSearchResults>();
        refused.SetupSequence(results => results.HasMoreAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(true).ReturnsAsync(false);
        refused.Setup(results => results.NextAsync(It.IsAny<CancellationToken>())).ThrowsAsync(
            new LdapReferralException("Referral", LdapException.Referral, "0000202B: RefErr: DSID-03100835"));
        _connection.Setup(connection => connection.SearchAsync(
            It.IsAny<string>(),
            It.IsAny<int>(),
            "(title=admin)",
            It.IsAny<string[]>(),
            false,
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(refused.Object);

        // Act
        var operation = () => _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None);

        // Assert
        Assert.ThrowsAsync<LdapReferralException>(async () => await operation().ConfigureAwait(false));
    }

    [Test]
    public void AuthenticateAsync_Fails_WhenTheDirectoryDoesNotHoldTheRoleSearchBase()
    {
        // Arrange
        _settings.RoleBaseDn = "ou=groups,dc=other,dc=test";
        _settings.ViewerFilter = string.Empty;
        _settings.RequesterFilter = string.Empty;
        _settings.ManagerFilter = string.Empty;
        _settings.AdminFilter = "(member={dn})";
        _connection.Setup(connection => connection.ReadAsync(
            "ou=groups,dc=other,dc=test",
            It.IsAny<string[]>(),
            It.IsAny<LdapSearchConstraints>(),
            It.IsAny<CancellationToken>())).ThrowsAsync(new LdapReferralException());

        // Act
        var operation = () => _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None);

        // Assert
        Assert.ThrowsAsync<LdapReferralException>(async () => await operation().ConfigureAwait(false));
    }

    [Test]
    public void AuthenticateAsync_StopsAfterTheTimeout_WhenEverySearchIsSlow()
    {
        // Arrange
        _settings.TimeoutSeconds = 1;
        var requests = 0;
        _unmatched.Setup(results => results.HasMoreAsync(It.IsAny<CancellationToken>())).Returns(async () =>
        {
            requests++;
            await Task.Delay(TimeSpan.FromMilliseconds(600)).ConfigureAwait(false);
            return false;
        });

        // Act
        var operation = () => _subject.AuthenticateAsync(_settings, "alice", "user-password", CancellationToken.None);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(operation, Throws.InstanceOf<OperationCanceledException>());
            Assert.That(requests, Is.EqualTo(2));
        }
    }
}
