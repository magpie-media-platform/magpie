using System;
using System.Net.Http;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.OpenIdConnect;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Security;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.OpenIdConnect;

[TestFixture]
public sealed class SignInEventsTests
{
    private readonly AuthenticationScheme _scheme = new(
        "magpie-openid-connect",
        null,
        typeof(OpenIdConnectHandler));

    private readonly Guid _userId = new("2f0c3ef4-6b63-4a38-9d1e-5b0f9a7c3d21");
    private Mock<IUserService> _users = null!;
    private Mock<IOptionsMonitorCache<OpenIdConnectOptions>> _optionsCache = null!;
    private ServiceProvider _services = null!;
    private SettingsGroupDetail _group = null!;
    private OpenIdConnectOptionsSetup _optionsSetup = null!;
    private OpenIdConnectOptions _options = null!;
    private SignInEvents _subject = null!;
    private DefaultHttpContext _context = null!;
    private AuthenticationProperties _properties = null!;
    private AuthenticationTicket _ticket = null!;

    [SetUp]
    public void SetUp()
    {
        _group = new SettingsGroupDetail
        {
            Group = new SettingsGroup
            {
                Name = "magpie.openid-connect",
                Settings =
                {
                    new Setting { Key = "enabled", Value = "true" },
                    new Setting { Key = "authority", Value = "https://auth.example.test" },
                    new Setting { Key = "clientId", Value = "magpie" },
                    new Setting { Key = "clientSecret", Value = "protected:client-secret" }
                }
            }
        };
        var settings = new Mock<ISettingsService>();
        settings.Setup(service => service.GetExtensionGroupAsync(
                new Guid("bd62432c-3a87-4ea6-9ef6-08b109d52377"),
                "magpie.openid-connect",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _group);
        var keyId = "key-1";
        var protector = new Mock<IDataProtectionProvider>();
        protector.Setup(provider => provider.TryGetKeyId("protected:client-secret", out keyId)).Returns(true);
        protector.Setup(provider => provider.Unprotect("protected:client-secret")).Returns("client-secret");
        _services = new ServiceCollection()
            .AddSingleton(settings.Object)
            .AddSingleton(protector.Object)
            .AddScoped<SettingsReader>()
            .BuildServiceProvider();
        _optionsCache = new Mock<IOptionsMonitorCache<OpenIdConnectOptions>>();
        _optionsSetup = new OpenIdConnectOptionsSetup(
            _services.GetRequiredService<IServiceScopeFactory>(),
            protector.Object,
            _optionsCache.Object,
            Mock.Of<IHttpClientFactory>(),
            NullLogger<OpenIdConnectOptionsSetup>.Instance);
        _options = new OpenIdConnectOptions();
        _optionsSetup.Configure("magpie-openid-connect", _options);
        _users = new Mock<IUserService>();
        _users.Setup(users => users.CreateExternalAsync(It.IsAny<ExternalUserCreate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User
            {
                Id = _userId,
                Username = "alice",
                ExtensionId = new Guid("bd62432c-3a87-4ea6-9ef6-08b109d52377"),
                ProviderType = "openid-connect",
                ExternalId = "[\"https://auth.example.test\",\"subject-1\"]",
                Role = Role.Viewer,
                Enabled = true
            });
        _users.Setup(users => users.GetAuthenticationUserAsync(_userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new User
            {
                Id = _userId,
                Username = "alice",
                ExtensionId = new Guid("bd62432c-3a87-4ea6-9ef6-08b109d52377"),
                ProviderType = "openid-connect",
                ExternalId = "[\"https://auth.example.test\",\"subject-1\"]",
                Role = Role.Viewer,
                Enabled = true
            });
        var tokens = new Mock<ITokenService>();
        tokens.Setup(service => service.GenerateAccessTokenAsync(It.IsAny<User>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssuedAccessToken(
                "access-token",
                new DateTime(2026, 11, 4, 1, 0, 0, DateTimeKind.Utc),
                "jti-1"));
        tokens.Setup(service => service.GenerateRefreshTokenAsync(_userId, "jti-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssuedToken("refresh-token", new DateTime(2026, 11, 11, 0, 0, 0, DateTimeKind.Utc)));
        _subject = new SignInEvents(
            _optionsSetup,
            new SettingsReader(settings.Object, protector.Object),
            new AccountSignIn(
                _users.Object,
                tokens.Object,
                new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 0, 0, 0, TimeSpan.Zero)),
                NullLogger<AccountSignIn>.Instance),
            NullLogger<SignInEvents>.Instance);
        _context = new DefaultHttpContext();
        _properties = new AuthenticationProperties();
        _properties.Items[Constants.SettingsFingerprintItem] = _optionsSetup.GetSettings(_options)!.Fingerprint();
        _properties.Items["magpie.returnUrl"] = "/library";
        _ticket = new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("sub", "subject-1", ClaimValueTypes.String, "https://auth.example.test"),
                    new Claim("preferred_username", "alice")
                ],
                "oidc")),
            _properties,
            "magpie-openid-connect");
    }

    [TearDown]
    public void TearDown()
    {
        _services.Dispose();
    }

    [Test]
    public async Task TicketReceived_RedirectsToSignedInLogin_WhenAccountIsReady()
    {
        // Arrange
        await _subject
            .MessageReceived(new MessageReceivedContext(_context, _scheme, _options, _properties))
            .ConfigureAwait(false);
        var ticketContext = new TicketReceivedContext(_context, _scheme, _options, _ticket);

        // Act
        await _subject.TicketReceived(ticketContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ticketContext.Result?.Handled, Is.True);
            Assert.That(
                _context.Response.Headers.Location.ToString(),
                Is.EqualTo("/login?externalSignIn=complete&returnUrl=%2Flibrary"));
        }
    }

    [Test]
    public async Task TicketReceived_RejectsSignIn_WhenRoleBindingsChangeDuringTokenExchange()
    {
        // Arrange
        await _subject
            .MessageReceived(new MessageReceivedContext(_context, _scheme, _options, _properties))
            .ConfigureAwait(false);
        _group.Group.Settings.Add(new Setting { Key = "adminValues", Value = "new-group" });
        var ticketContext = new TicketReceivedContext(_context, _scheme, _options, _ticket);

        // Act
        await _subject.TicketReceived(ticketContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ticketContext.Result?.Handled, Is.True);
            Assert.That(_context.Response.Headers.Location.ToString(), Is.EqualTo("/login?externalSignIn=failed"));
            Assert.That(_context.Response.Headers.SetCookie.ToString(), Is.Empty);
            _users.VerifyNoOtherCalls();
        }
    }

    [Test]
    public async Task TicketReceived_RedirectsToFailedLogin_WhenAccountStepThrows()
    {
        // Arrange
        _users.Setup(users => users.CreateExternalAsync(It.IsAny<ExternalUserCreate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The user repository is unavailable."));
        await _subject
            .MessageReceived(new MessageReceivedContext(_context, _scheme, _options, _properties))
            .ConfigureAwait(false);
        var ticketContext = new TicketReceivedContext(_context, _scheme, _options, _ticket);

        // Act
        await _subject.TicketReceived(ticketContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ticketContext.Result?.Handled, Is.True);
            Assert.That(_context.Response.Headers.Location.ToString(), Is.EqualTo("/login?externalSignIn=failed"));
            Assert.That(_context.Response.Headers.SetCookie.ToString(), Is.Empty);
        }
    }

    [Test]
    public async Task TicketReceived_PropagatesCancellation_WhenCallerAbortsRequest()
    {
        // Arrange
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync().ConfigureAwait(false);
        _context.RequestAborted = aborted.Token;
        _users.Setup(users => users.CreateExternalAsync(It.IsAny<ExternalUserCreate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(aborted.Token));
        await _subject
            .MessageReceived(new MessageReceivedContext(_context, _scheme, _options, _properties))
            .ConfigureAwait(false);
        var ticketContext = new TicketReceivedContext(_context, _scheme, _options, _ticket);

        // Act
        var operation = () => _subject.TicketReceived(ticketContext);

        // Assert
        Assert.That(operation, Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task MessageReceived_FailsAndRebuildsOptions_WhenSettingsChangedDuringSignIn()
    {
        // Arrange
        _group.Group.Settings.Add(new Setting { Key = "displayName", Value = "Authelia" });
        var messageContext = new MessageReceivedContext(_context, _scheme, _options, _properties);

        // Act
        await _subject.MessageReceived(messageContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                messageContext.Result?.Failure?.Message,
                Is.EqualTo("The OpenID Connect settings changed during sign-in."));
            _optionsCache.Verify(cache => cache.TryRemove("magpie-openid-connect"), Times.Once);
        }
    }

    [Test]
    public async Task MessageReceived_ReportsAnInvalidState_WhenItCannotBeRead()
    {
        // Arrange
        var message = new MessageReceivedContext(_context, _scheme, _options, null);

        // Act
        await _subject.MessageReceived(message).ConfigureAwait(false);

        // Assert
        Assert.That(
            message.Result?.Failure?.Message,
            Is.EqualTo("The sign-in state is missing, expired, or not from this Magpie installation."));
    }

    [Test]
    public async Task MessageReceived_RejectsOldChallenge_WhenOptionsWereRebuiltAfterSettingsChanged()
    {
        // Arrange
        _group.Group.Settings.Add(new Setting { Key = "adminValues", Value = "new-group" });
        var options = new OpenIdConnectOptions();
        _optionsSetup.Configure("magpie-openid-connect", options);
        var message = new MessageReceivedContext(_context, _scheme, options, _properties);

        // Act
        await _subject.MessageReceived(message).ConfigureAwait(false);

        // Assert
        Assert.That(
            message.Result?.Failure?.Message,
            Is.EqualTo("The OpenID Connect settings changed during sign-in."));
    }

    [Test]
    public async Task MessageReceived_RejectsNewChallenge_WhenThisRequestStillHasTheOldOptions()
    {
        // Arrange
        _group.Group.Settings.Add(new Setting { Key = "roleClaim", Value = "roles" });
        var updated = new OpenIdConnectOptions();
        _optionsSetup.Configure("magpie-openid-connect", updated);
        _properties.Items[Constants.SettingsFingerprintItem] = _optionsSetup.GetSettings(updated)!.Fingerprint();
        var message = new MessageReceivedContext(_context, _scheme, _options, _properties);

        // Act
        await _subject.MessageReceived(message).ConfigureAwait(false);

        // Assert
        Assert.That(
            message.Result?.Failure?.Message,
            Is.EqualTo("The OpenID Connect settings changed during sign-in."));
    }

    [Test]
    public async Task RemoteFailure_RethrowsCancellation_WhenCallerAbortsRequest()
    {
        // Arrange
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync().ConfigureAwait(false);
        _context.RequestAborted = aborted.Token;
        var failureContext = new RemoteFailureContext(
            _context,
            _scheme,
            new OpenIdConnectOptions(),
            new TaskCanceledException("The request was canceled."));

        // Act
        var operation = () => _subject.RemoteFailure(failureContext);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(operation, Throws.InstanceOf<TaskCanceledException>());
            Assert.That(failureContext.Result, Is.Null);
            Assert.That(_context.Response.Headers.Location.ToString(), Is.Empty);
        }
    }

    [Test]
    public async Task RemoteFailure_RedirectsToFailedLogin_WhenBackchannelTimesOut()
    {
        // Arrange
        var failureContext = new RemoteFailureContext(
            _context,
            _scheme,
            new OpenIdConnectOptions(),
            new TaskCanceledException("The HTTP request timed out.", new TimeoutException()));

        // Act
        await _subject.RemoteFailure(failureContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failureContext.Result?.Handled, Is.True);
            Assert.That(_context.Response.Headers.Location.ToString(), Is.EqualTo("/login?externalSignIn=failed"));
        }
    }
}
