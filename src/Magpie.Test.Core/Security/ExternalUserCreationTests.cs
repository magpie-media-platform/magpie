using System;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Repositories;
using Magpie.Abstractions.Security;
using Magpie.Core.Security;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Paging;

using Microsoft.EntityFrameworkCore;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Security;

[TestFixture]
public sealed class ExternalUserCreationTests
{
    private Mock<IUserRepository> _users = null!;
    private Mock<IPasswordHasher> _hasher = null!;
    private UserService _subject = null!;
    private ExternalUserCreate _create = null!;
    private User _existing = null!;

    [SetUp]
    public void SetUp()
    {
        _create = new ExternalUserCreate
        {
            ExtensionId = new Guid("e33823db-1cd4-4dde-ae5a-8fe2bc870163"),
            ProviderType = "ldap",
            ExternalId = "directory-account-1",
            Username = "alice",
            Email = "alice@example.test",
            Role = Role.Requester
        };
        _existing = new User
        {
            Id = new Guid("4c920221-38fc-43b9-8654-be9b832cc19b"),
            ExtensionId = _create.ExtensionId,
            ProviderType = "ldap",
            ExternalId = "directory-account-1",
            Username = "alice",
            Role = Role.Viewer,
            Enabled = false
        };
        _users = new Mock<IUserRepository>();
        _users.Setup(repository => repository.QueryAsync(
            It.IsAny<UserQuery>(),
            It.IsAny<PagingParameter>(),
            It.IsAny<SortParameter?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new PagedList<User>());
        _users.Setup(repository => repository.CreateAsync(
            It.IsAny<User>(),
            null,
            It.IsAny<CancellationToken>())).ReturnsAsync((User user, Guid? actor, CancellationToken token) => user);
        _hasher = new Mock<IPasswordHasher>();
        var transactions = new Mock<ITransactionManager>();
        transactions.Setup(manager => manager.ExecuteWithTransactionAsync(
                It.IsAny<Func<CancellationToken, Task<User?>>>(),
                It.IsAny<CancellationToken>()))
            .Returns<Func<CancellationToken, Task<User?>>, CancellationToken>((operation, token) => operation(token));
        _subject = new UserService(
            _users.Object,
            Mock.Of<IRefreshTokenRepository>(),
            _hasher.Object,
            new DefaultPasswordPolicy(),
            transactions.Object,
            TimeProvider.System);
    }

    [Test]
    public async Task FindExternalAsync_ReturnsExactAccount_WhenEarlierPageContainsOnlyOtherIdentities()
    {
        // Arrange
        _users.Setup(repository => repository.QueryAsync(
            It.Is<UserQuery>(query => query.ProviderType == "ldap" && query.ExternalId == "directory-account-1"),
            It.Is<PagingParameter>(paging => paging.PageNumber == 1),
            null,
            It.IsAny<CancellationToken>())).ReturnsAsync(new PagedList<User>
            {
                Items =
                [
                    _existing with { ExternalId = "DIRECTORY-ACCOUNT-1" },
                    _existing with { ProviderType = "LDAP" },
                    _existing with { ExtensionId = Guid.Empty }
                ],
                TotalItems = 1001
            });
        _users.Setup(repository => repository.QueryAsync(
            It.Is<UserQuery>(query => query.ProviderType == "ldap" && query.ExternalId == "directory-account-1"),
            It.Is<PagingParameter>(paging => paging.PageNumber == 2),
            null,
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<User> { Items = [_existing], TotalItems = 1001 });

        // Act
        var account = await _subject.FindExternalAsync(_create.ExtensionId, "ldap", "directory-account-1")
            .ConfigureAwait(false);

        // Assert
        Assert.That(account, Is.SameAs(_existing));
    }

    [Test]
    public async Task CreateExternalAsync_CreatesPasswordlessAccount_WhenIdentityIsNew()
    {
        // Arrange
        _create.Username = " alice ";

        // Act
        var user = await _subject.CreateExternalAsync(_create).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(user, Is.Not.Null);
            Assert.That(user!.Id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(user.Username, Is.EqualTo("alice"));
            Assert.That(user.Email, Is.EqualTo("alice@example.test"));
            Assert.That(user.Role, Is.EqualTo(Role.Requester));
            Assert.That(user.ProviderType, Is.EqualTo("ldap"));
            Assert.That(user.ExternalId, Is.EqualTo("directory-account-1"));
            Assert.That(user.Enabled, Is.True);
            Assert.That(user.PasswordHash, Is.Null);
            Assert.That(user.PasswordSalt, Is.Null);
            _hasher.VerifyNoOtherCalls();
        }
    }

    [Test]
    public async Task CreateExternalAsync_PreservesExistingAccount_WhenDirectoryUsernameChanges()
    {
        // Arrange
        _create.Username = "alice-renamed";
        _users.Setup(repository => repository.QueryAsync(
            It.Is<UserQuery>(query => query.ExternalId == "directory-account-1"),
            It.IsAny<PagingParameter>(),
            It.IsAny<SortParameter?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new PagedList<User> { Items = [_existing], TotalItems = 1 });

        // Act
        var user = await _subject.CreateExternalAsync(_create).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(user, Is.SameAs(_existing));
            Assert.That(user!.Enabled, Is.False);
            Assert.That(user.Role, Is.EqualTo(Role.Viewer));
            _users.Verify(repository => repository.CreateAsync(
                It.IsAny<User>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task CreateExternalAsync_CreatesSeparateAccount_WhenQueryMatchesCaseVariantIdentity()
    {
        // Arrange
        _existing.ExternalId = "DIRECTORY-ACCOUNT-1";
        _users.Setup(repository => repository.QueryAsync(
            It.Is<UserQuery>(query => query.ExternalId == "directory-account-1"),
            It.IsAny<PagingParameter>(),
            It.IsAny<SortParameter?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new PagedList<User> { Items = [_existing], TotalItems = 1 });

        // Act
        var user = await _subject.CreateExternalAsync(_create).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(user, Is.Not.SameAs(_existing));
            Assert.That(user!.ExternalId, Is.EqualTo("directory-account-1"));
            _users.Verify(repository => repository.CreateAsync(
                It.IsAny<User>(),
                null,
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task CreateExternalAsync_RejectsCollision_WhenUsernameBelongsToLocalAccount()
    {
        // Arrange
        _existing.ProviderType = "local";
        _existing.ExternalId = null;
        _users.Setup(repository => repository.QueryAsync(
            It.Is<UserQuery>(query => query.Username == "alice"),
            It.IsAny<PagingParameter>(),
            It.IsAny<SortParameter?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(new PagedList<User> { Items = [_existing], TotalItems = 1 });

        // Act
        var user = await _subject.CreateExternalAsync(_create).ConfigureAwait(false);

        // Assert
        Assert.That(user, Is.Null);
        _users.Verify(repository => repository.CreateAsync(
            It.IsAny<User>(),
            It.IsAny<Guid?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task CreateExternalAsync_ReturnsWinner_WhenIdentityAppearsWhileWaitingForTheLock()
    {
        // Arrange
        _users.SetupSequence(repository => repository.QueryAsync(
            It.Is<UserQuery>(query => query.ExternalId == "directory-account-1"),
            It.IsAny<PagingParameter>(),
            It.IsAny<SortParameter?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<User>())
            .ReturnsAsync(new PagedList<User> { Items = [_existing], TotalItems = 1 });

        // Act
        var user = await _subject.CreateExternalAsync(_create).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(user, Is.SameAs(_existing));
            _users.Verify(repository => repository.LockAuthorizationAsync(
                new Guid("11111111-1111-1111-1111-111111111111"),
                It.IsAny<CancellationToken>()), Times.Once);
            _users.Verify(repository => repository.CreateAsync(
                It.IsAny<User>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task CreateExternalAsync_ReturnsWinner_WhenAConcurrentInsertWins()
    {
        // Arrange
        _users.SetupSequence(repository => repository.QueryAsync(
            It.Is<UserQuery>(query => query.ExternalId == "directory-account-1"),
            It.IsAny<PagingParameter>(),
            It.IsAny<SortParameter?>(),
            It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<User>())
            .ReturnsAsync(new PagedList<User>())
            .ReturnsAsync(new PagedList<User> { Items = [_existing], TotalItems = 1 });
        _users.Setup(repository => repository.CreateAsync(
            It.IsAny<User>(),
            null,
            It.IsAny<CancellationToken>())).ThrowsAsync(new DbUpdateException("Concurrent registration"));

        // Act
        var user = await _subject.CreateExternalAsync(_create).ConfigureAwait(false);

        // Assert
        Assert.That(user, Is.SameAs(_existing));
    }

    [Test]
    public async Task CreateExternalAsync_AssignsANewId_WhenThePreviousAccountNoLongerExists()
    {
        // Arrange
        var first = await _subject.CreateExternalAsync(_create).ConfigureAwait(false);

        // Act
        var second = await _subject.CreateExternalAsync(_create).ConfigureAwait(false);

        // Assert
        Assert.That(first!.Id, Is.Not.EqualTo(second!.Id));
    }

    [TestCase("local")]
    [TestCase("system")]
    [TestCase("LOCAL")]
    public void CreateExternalAsync_RejectsReservedProvider_WhenProviderIsBuiltIn(string provider)
    {
        // Arrange
        _create.ProviderType = provider;

        // Act
        var operation = () => _subject.CreateExternalAsync(_create);

        // Assert
        Assert.ThrowsAsync<MagpieException>(async () => await operation().ConfigureAwait(false));
    }
}
