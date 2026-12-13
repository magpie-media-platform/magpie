using System;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Ldap;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Ldap;

[TestFixture]
public sealed class LdapCredentialProviderTests
{
    private Mock<ILdapDirectory> _directory = null!;
    private Mock<IUserService> _users = null!;
    private LdapCredentialProvider _subject = null!;
    private LdapIdentity _identity = null!;
    private User _account = null!;
    private SettingsGroup _group = null!;

    [SetUp]
    public void SetUp()
    {
        _identity = new LdapIdentity("stable-id", "alice", "alice@example.test", Role.Viewer);
        _account = new User
        {
            Id = new Guid("fc0e6c92-eeaf-47bf-b31c-712078112bb9"),
            ExtensionId = LdapExtension.ExtensionId,
            ProviderType = "ldap",
            ExternalId = "stable-id",
            Username = "alice",
            Role = Role.Viewer,
            Enabled = true
        };
        _directory = new Mock<ILdapDirectory>();
        _directory.Setup(directory => directory.AuthenticateAsync(
            It.IsAny<LdapSettings>(),
            "alice@example.test",
            "password",
            It.IsAny<CancellationToken>())).ReturnsAsync(() => _identity);
        _group = new SettingsGroup
        {
            Name = LdapExtension.GroupName,
            ExtensionId = LdapExtension.ExtensionId,
            Settings = { new Setting { Key = "enabled", Value = "true" } }
        };
        var settings = new Mock<ISettingsService>();
        settings.Setup(service => service.GetExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            It.IsAny<CancellationToken>())).ReturnsAsync(new SettingsGroupDetail { Group = _group });
        _users = new Mock<IUserService>();
        _users.Setup(users => users.CreateExternalAsync(
            It.IsAny<ExternalUserCreate>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(_account);
        _users.Setup(users => users.GetAuthenticationUserAsync(
            _account.Id,
            It.IsAny<CancellationToken>())).ReturnsAsync(_account);
        _subject = new LdapCredentialProvider(
            _directory.Object,
            settings.Object,
            _users.Object,
            Mock.Of<IDataProtectionProvider>(),
            TimeProvider.System,
            NullLogger<LdapCredentialProvider>.Instance);
    }

    [Test]
    public async Task VerifyCredentialsAsync_RegistersResolvedIdentity_WhenLoginUsesEmail()
    {
        // Arrange
        // Act
        var user = await _subject.VerifyCredentialsAsync("alice@example.test", "password").ConfigureAwait(false);

        // Assert
        Assert.That(user, Is.SameAs(_account));
        _users.Verify(
            users => users.CreateExternalAsync(
                It.Is<ExternalUserCreate>(create => create.ProviderType == "ldap" &&
                    create.ExtensionId == LdapExtension.ExtensionId && create.Username == "alice" &&
                    create.ExternalId == "stable-id" && create.Email == "alice@example.test" &&
                    create.Role == Role.Viewer),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestCase(Role.Viewer, Role.Manager)]
    [TestCase(Role.Admin, Role.Viewer)]
    public async Task VerifyCredentialsAsync_UpdatesRole_WhenDirectoryBindingsChange(Role before, Role after)
    {
        // Arrange
        _account.Role = before;
        _identity = _identity with { Role = after };
        _users.Setup(users => users.SetRoleAsync(
            _account.Id,
            after,
            _account.Id,
            It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _users.Setup(users => users.GetAuthenticationUserAsync(
            _account.Id,
            It.IsAny<CancellationToken>())).ReturnsAsync(_account with { Role = after });

        // Act
        var user = await _subject.VerifyCredentialsAsync("alice@example.test", "password").ConfigureAwait(false);

        // Assert
        Assert.That(user!.Role, Is.EqualTo(after));
        _users.Verify(
            users => users.SetRoleAsync(
                _account.Id,
                after,
                _account.Id,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task VerifyCredentialsAsync_RejectsLogin_WhenRoleChangeIsRejected()
    {
        // Arrange
        _account.Role = Role.Admin;

        // Act
        var user = await _subject.VerifyCredentialsAsync("alice@example.test", "password").ConfigureAwait(false);

        // Assert
        Assert.That(user, Is.Null);
        _users.Verify(
            users => users.GetAuthenticationUserAsync(
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [TestCase(false, null)]
    [TestCase(true, "9999-01-01T00:00:00Z")]
    public async Task VerifyCredentialsAsync_RejectsLogin_WhenAccountIsDisabledOrLocked(bool enabled, string? lockDate)
    {
        // Arrange
        _account.Enabled = enabled;
        _account.LockedUntil = lockDate is null
            ? null
            : DateTime.Parse(lockDate, System.Globalization.CultureInfo.InvariantCulture);

        // Act
        var user = await _subject.VerifyCredentialsAsync("alice@example.test", "password").ConfigureAwait(false);

        // Assert
        Assert.That(user, Is.Null);
        _users.Verify(
            users => users.SetRoleAsync(
                It.IsAny<Guid>(),
                It.IsAny<Role>(),
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task VerifyCredentialsAsync_UsesExistingAccount_WhenRegistrationIsDisabled()
    {
        // Arrange
        _group.Settings.Add(new Setting { Key = "autoRegister", Value = "false" });
        _users.Setup(users => users.FindExternalAsync(
            LdapExtension.ExtensionId,
            "ldap",
            "stable-id",
            It.IsAny<CancellationToken>())).ReturnsAsync(_account);

        // Act
        var user = await _subject.VerifyCredentialsAsync("alice@example.test", "password").ConfigureAwait(false);

        // Assert
        Assert.That(user, Is.SameAs(_account));
        _users.Verify(
            users => users.CreateExternalAsync(
                It.IsAny<ExternalUserCreate>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task VerifyCredentialsAsync_RejectsLogin_WhenDirectoryFails()
    {
        // Arrange
        _directory.Setup(directory => directory.AuthenticateAsync(
            It.IsAny<LdapSettings>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Directory unavailable"));

        // Act
        var user = await _subject.VerifyCredentialsAsync("alice@example.test", "password").ConfigureAwait(false);

        // Assert
        Assert.That(user, Is.Null);
        _users.VerifyNoOtherCalls();
    }

    [TestCase("", "password")]
    [TestCase("alice", "")]
    public async Task VerifyCredentialsAsync_RejectsLogin_WhenCredentialsAreEmpty(string username, string password)
    {
        // Arrange
        // Act
        var user = await _subject.VerifyCredentialsAsync(username, password).ConfigureAwait(false);

        // Assert
        Assert.That(user, Is.Null);
        _directory.VerifyNoOtherCalls();
        _users.VerifyNoOtherCalls();
    }
}
