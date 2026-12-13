using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.OpenIdConnect;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Security;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.OpenIdConnect;

[TestFixture]
public sealed class AccountSignInTests
{
    private const string ExternalId = "[\"https://auth.example.test\",\"subject-1\"]";

    private const string CaseVariantExternalId = "[\"https://auth.example.test\",\"SUBJECT-1\"]";

    private readonly Guid _userId = new("2f0c3ef4-6b63-4a38-9d1e-5b0f9a7c3d21");
    private Mock<IUserService> _users = null!;
    private Mock<ITokenService> _tokens = null!;
    private AccountSignIn _subject = null!;
    private OpenIdConnectSettings _settings = null!;
    private ClaimsPrincipal _principal = null!;
    private DefaultHttpContext _context = null!;
    private User _stored = null!;

    [SetUp]
    public void SetUp()
    {
        _settings = new OpenIdConnectSettings
        {
            Enabled = true,
            DisplayName = "Authelia",
            Authority = "https://auth.example.test",
            ClientId = "magpie",
            ClientSecret = "client-secret",
            Scopes = "openid profile email groups",
            UsernameClaim = "preferred_username",
            EmailClaim = "email",
            RoleClaim = "groups",
            RequesterValues = "magpie-requesters",
            ManagerValues = "magpie-managers",
            AdminValues = "magpie-admins",
            AutoRegister = true
        };
        _principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("sub", "subject-1", ClaimValueTypes.String, "https://auth.example.test"),
                new Claim("preferred_username", "alice"),
                new Claim("email", "alice@example.test"),
                new Claim("groups", "magpie-requesters"),
                new Claim("groups", "magpie-admins")
            ],
            "oidc"));
        _stored = new User
        {
            Id = _userId,
            Username = "alice",
            ExtensionId = new Guid("bd62432c-3a87-4ea6-9ef6-08b109d52377"),
            ProviderType = "openid-connect",
            ExternalId = ExternalId,
            Role = Role.Admin,
            Enabled = true
        };
        _users = new Mock<IUserService>();
        _users.Setup(users => users.CreateExternalAsync(It.IsAny<ExternalUserCreate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _stored with { });
        _users.Setup(users => users.GetAuthenticationUserAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _stored with { });
        _users.Setup(users => users.SetRoleAsync(_userId, It.IsAny<Role>(), _userId, It.IsAny<CancellationToken>()))
            .Callback((Guid _, Role role, Guid _, CancellationToken _) => _stored.Role = role)
            .ReturnsAsync(true);
        _tokens = new Mock<ITokenService>();
        _tokens.Setup(tokens => tokens.GenerateAccessTokenAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssuedAccessToken(
                "access-token",
                new DateTime(2026, 11, 4, 1, 0, 0, DateTimeKind.Utc),
                "jti-1"));
        _tokens.Setup(tokens => tokens.GenerateRefreshTokenAsync(_userId, "jti-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssuedToken("refresh-token", new DateTime(2026, 11, 11, 0, 0, 0, DateTimeKind.Utc)));
        _subject = new AccountSignIn(
            _users.Object,
            _tokens.Object,
            new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero)),
            NullLogger<AccountSignIn>.Instance);
        _context = new DefaultHttpContext();
    }

    [Test]
    public async Task SignInAsync_RegistersIssuerAndSubjectWithHighestRole_WhenIdentityIsNew()
    {
        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.True);
            _users.Verify(users => users.CreateExternalAsync(
                new ExternalUserCreate
                {
                    ExtensionId = new Guid("bd62432c-3a87-4ea6-9ef6-08b109d52377"),
                    ProviderType = "openid-connect",
                    ExternalId = ExternalId,
                    Username = "alice",
                    Email = "alice@example.test",
                    Role = Role.Admin
                },
                It.IsAny<CancellationToken>()), Times.Once);
            _users.Verify(
                users => users.SetRoleAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Role>(),
                    It.IsAny<Guid>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.That(
                _context.Response.Headers.SetCookie.ToString(),
                Is.EqualTo(
                    "magpie.refresh.80=refresh-token; expires=Wed, 11 Nov 2026 00:00:00 GMT; " +
                    "path=/api/auth; samesite=strict; httponly"));
        }
    }

    [Test]
    public async Task SignInAsync_RecordsSignInBeforeIssuingTokens_WhenAccountIsReady()
    {
        // Arrange
        var calls = new List<string>();
        _users.Setup(users => users.RecordSignInAsync(_userId, It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("record"))
            .Returns(Task.CompletedTask);
        _tokens.Setup(tokens => tokens.GenerateAccessTokenAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("token"))
            .ReturnsAsync(new IssuedAccessToken(
                "access-token",
                new DateTime(2026, 11, 4, 1, 0, 0, DateTimeKind.Utc),
                "jti-1"));

        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.True);
            Assert.That(calls, Is.EqualTo(["record", "token"]));
        }
    }

    [Test]
    public async Task SignInAsync_IssuesTokensForReevaluatedRole_WhenBindingsChanged()
    {
        // Arrange
        _stored.Role = Role.Viewer;

        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.True);
            _users.Verify(users => users.SetRoleAsync(
                _userId,
                Role.Admin,
                _userId,
                It.IsAny<CancellationToken>()), Times.Once);
            _tokens.Verify(tokens => tokens.GenerateAccessTokenAsync(
                It.Is<User>(user => user.Role == Role.Admin),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task SignInAsync_IssuesNoTokens_WhenRoleChangeIsRefused()
    {
        // Arrange
        _stored.Role = Role.Viewer;
        _users.Setup(users => users.SetRoleAsync(_userId, It.IsAny<Role>(), _userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.False);
            _tokens.VerifyNoOtherCalls();
            _users.Verify(
                users => users.RecordSignInAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.That(_context.Response.Headers.SetCookie.ToString(), Is.Empty);
        }
    }

    [TestCase(false, 0, ExternalId)]
    [TestCase(true, 5, ExternalId)]
    [TestCase(true, 0, "[\"https://AUTH.example.test\",\"SUBJECT-1\"]")]
    public async Task SignInAsync_IssuesNoTokens_WhenAccountCannotSignIn(
        bool enabled,
        int lockedMinutes,
        string storedExternalId)
    {
        // Arrange
        _stored.Enabled = enabled;
        _stored.LockedUntil = new DateTime(2026, 11, 4, 0, lockedMinutes, 0, DateTimeKind.Utc);
        _stored.ExternalId = storedExternalId;

        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.False);
            _tokens.VerifyNoOtherCalls();
            _users.Verify(
                users => users.RecordSignInAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task SignInAsync_IssuesNoTokens_WhenUsernameBelongsToAnotherAccount()
    {
        // Arrange
        _users.Setup(users => users.CreateExternalAsync(It.IsAny<ExternalUserCreate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((User?)null);

        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.False);
            _tokens.VerifyNoOtherCalls();
            _users.Verify(
                users => users.RecordSignInAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task SignInAsync_ChangesToViewerAndIssuesTokens_WhenNoBindingMatches()
    {
        // Arrange
        _settings.RequesterValues = "other-group";
        _settings.AdminValues = "other-group";

        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.True);
            _users.Verify(users => users.SetRoleAsync(
                _userId,
                Role.Viewer,
                _userId,
                It.IsAny<CancellationToken>()), Times.Once);
            _tokens.Verify(tokens => tokens.GenerateAccessTokenAsync(
                It.Is<User>(user => user.Role == Role.Viewer),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task SignInAsync_RegistersWithoutEmail_WhenEmailClaimIsEmpty()
    {
        // Arrange
        _settings.EmailClaim = string.Empty;

        // Act
        await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None).ConfigureAwait(false);

        // Assert
        _users.Verify(
            users => users.CreateExternalAsync(
                It.Is<ExternalUserCreate>(create => create.Email == null),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task SignInAsync_RejectsIdentity_WhenUsernameClaimIsMissing()
    {
        // Arrange
        _settings.UsernameClaim = "nickname";

        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.False);
            _users.VerifyNoOtherCalls();
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SignInAsync_UsesOnlyExactLinkedAccount_WhenRegistrationIsOff(bool linked)
    {
        // Arrange
        _settings.AutoRegister = false;
        _users.Setup(users => users.FindExternalAsync(
                new Guid("bd62432c-3a87-4ea6-9ef6-08b109d52377"),
                "openid-connect",
                ExternalId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(linked ? _stored : _stored with { ExternalId = CaseVariantExternalId });

        // Act
        var signedIn = await _subject.SignInAsync(_context, _principal, _settings, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signedIn, Is.EqualTo(linked));
            _users.Verify(
                users => users.CreateExternalAsync(It.IsAny<ExternalUserCreate>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }
}
