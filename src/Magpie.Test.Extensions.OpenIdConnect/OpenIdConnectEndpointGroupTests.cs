using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.OpenIdConnect;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Patch;
using Magpie.Sdk.Api;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.OpenIdConnect;

[TestFixture]
public sealed class OpenIdConnectEndpointGroupTests
{
    private readonly Guid _extensionId = new("bd62432c-3a87-4ea6-9ef6-08b109d52377");
    private Mock<ISettingsService> _settings = null!;
    private Mock<IDataProtectionProvider> _protector = null!;
    private Mock<IOptionsMonitorCache<OpenIdConnectOptions>> _optionsCache = null!;
    private Mock<IAuthenticationHandlerProvider> _handlers = null!;
    private Mock<IAuthenticationService> _authentication = null!;
    private ServiceProvider _services = null!;
    private OpenIdConnectOptionsSetup _optionsSetup = null!;
    private SettingsReader _reader = null!;
    private SettingsGroupDetail _group = null!;
    private DefaultHttpContext _context = null!;

    [SetUp]
    public async Task SetUp()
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
        _settings = new Mock<ISettingsService>();
        _settings.Setup(settings => settings.GetExtensionGroupAsync(
                _extensionId,
                "magpie.openid-connect",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _group);
        _protector = new Mock<IDataProtectionProvider>();
        var keyId = "key-1";
        _protector.Setup(protector => protector.TryGetKeyId("protected:client-secret", out keyId)).Returns(true);
        _protector.Setup(protector => protector.Unprotect("protected:client-secret")).Returns("client-secret");
        _optionsCache = new Mock<IOptionsMonitorCache<OpenIdConnectOptions>>();
        _authentication = new Mock<IAuthenticationService>();
        _handlers = new Mock<IAuthenticationHandlerProvider>();
        _services = new ServiceCollection()
            .AddSingleton(_authentication.Object)
            .AddSingleton(_settings.Object)
            .AddSingleton(_protector.Object)
            .AddScoped<SettingsReader>()
            .BuildServiceProvider();
        _optionsSetup = new OpenIdConnectOptionsSetup(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _protector.Object,
            _optionsCache.Object,
            Mock.Of<IHttpClientFactory>(),
            NullLogger<OpenIdConnectOptionsSetup>.Instance);
        var options = new OpenIdConnectOptions();
        _optionsSetup.Configure("magpie-openid-connect", options);
        _reader = new SettingsReader(_settings.Object, _protector.Object);
        _context = new DefaultHttpContext { RequestServices = _services };
        _context.Request.Path = "/api/oidc/login";
        options.EventsType = null;
        var handler = new OpenIdConnectHandler(
            Mock.Of<IOptionsMonitor<OpenIdConnectOptions>>(monitor => monitor.Get("magpie-openid-connect") == options),
            NullLoggerFactory.Instance,
            HtmlEncoder.Default,
            UrlEncoder.Default);
        await handler.InitializeAsync(
            new AuthenticationScheme("magpie-openid-connect", null, typeof(OpenIdConnectHandler)),
            _context).ConfigureAwait(false);
        _handlers.Setup(provider => provider.GetHandlerAsync(_context, "magpie-openid-connect")).ReturnsAsync(handler);
    }

    [TearDown]
    public void TearDown()
    {
        _services.Dispose();
    }

    [TestCase("/library?view=list", "/library?view=list")]
    [TestCase("/", "/")]
    [TestCase("//evil.example/path", "/")]
    [TestCase("/\\evil.example", "/")]
    [TestCase("https://evil.example", "/")]
    [TestCase("library", "/")]
    [TestCase("/\t/evil.example", "/")]
    [TestCase("/\n/evil.example", "/")]
    [TestCase("/library\r\n", "/")]
    [TestCase("/\u007f", "/")]
    [TestCase(null, "/")]
    public async Task LoginAsync_ChallengesWithLocalReturnUrl_WhenSettingsAreCurrent(string? returnUrl, string expected)
    {
        // Act
        var result = await OpenIdConnectEndpointGroup
            .LoginAsync(
                _context,
                _reader,
                _optionsSetup,
                _handlers.Object,
                NullLogger<OpenIdConnectEndpointGroup>.Instance,
                returnUrl,
                CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.TypeOf<EmptyHttpResult>());
            _authentication.Verify(
                authentication => authentication.ChallengeAsync(
                    _context,
                    "magpie-openid-connect",
                    It.Is<AuthenticationProperties>(properties =>
                        properties.Items.ContainsKey(Constants.SettingsFingerprintItem) &&
                        properties.Items["magpie.returnUrl"] == expected && properties.RedirectUri == "/")),
                Times.Once);
        }
    }

    [Test]
    public async Task LoginAsync_RedirectsToFailedLoginWithoutPartialCookies_WhenChallengeFails()
    {
        // Arrange
        _authentication
            .Setup(authentication => authentication.ChallengeAsync(
                _context,
                "magpie-openid-connect",
                It.IsAny<AuthenticationProperties>()))
            .Callback(() =>
                _context.Response.Headers.SetCookie = ".AspNetCore.Correlation.abc=N; path=/api/oidc/callback")
            .ThrowsAsync(new HttpRequestException("The provider is unavailable."));

        // Act
        var result = await OpenIdConnectEndpointGroup
            .LoginAsync(
                _context,
                _reader,
                _optionsSetup,
                _handlers.Object,
                NullLogger<OpenIdConnectEndpointGroup>.Instance,
                "/library",
                CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That((result as RedirectHttpResult)?.Url, Is.EqualTo("/login?externalSignIn=failed"));
            Assert.That(_context.Response.Headers.SetCookie.ToString(), Is.Empty);
        }
    }

    [Test]
    public async Task LoginAsync_RedirectsToFailedLogin_WhenSettingsCannotBeRead()
    {
        // Arrange
        _settings.Setup(settings => settings.GetExtensionGroupAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The database is unavailable."));

        // Act
        var result = await OpenIdConnectEndpointGroup
            .LoginAsync(
                _context,
                _reader,
                _optionsSetup,
                _handlers.Object,
                NullLogger<OpenIdConnectEndpointGroup>.Instance,
                "/library",
                CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That((result as RedirectHttpResult)?.Url, Is.EqualTo("/login?externalSignIn=failed"));
    }

    [Test]
    public async Task LoginAsync_PropagatesCancellation_WhenCallerAbortsDuringChallenge()
    {
        // Arrange
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync().ConfigureAwait(false);
        _authentication
            .Setup(authentication => authentication.ChallengeAsync(
                _context,
                "magpie-openid-connect",
                It.IsAny<AuthenticationProperties>()))
            .ThrowsAsync(new TaskCanceledException("The request was canceled.", null, aborted.Token));

        // Act
        var operation = () => OpenIdConnectEndpointGroup.LoginAsync(
            _context,
            _reader,
            _optionsSetup,
            _handlers.Object,
            NullLogger<OpenIdConnectEndpointGroup>.Instance,
            "/library",
            aborted.Token);

        // Assert
        Assert.That(operation, Throws.InstanceOf<TaskCanceledException>());
    }

    [TestCase("?returnUrl=%2Flibrary", "/api/oidc/login?returnUrl=%2Flibrary&refreshed=1")]
    [TestCase("?returnUrl=%2Flibrary&refreshed=1", "/login?externalSignIn=failed")]
    public async Task LoginAsync_RebuildsOptionsOnce_WhenSettingsChanged(string query, string expected)
    {
        // Arrange
        _context.Request.QueryString = new QueryString(query);
        _group.Group.Settings.Add(new Setting { Key = "displayName", Value = "Authelia" });

        // Act
        var result = await OpenIdConnectEndpointGroup
            .LoginAsync(
                _context,
                _reader,
                _optionsSetup,
                _handlers.Object,
                NullLogger<OpenIdConnectEndpointGroup>.Instance,
                "/library",
                CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.TypeOf<RedirectHttpResult>());
            Assert.That(((RedirectHttpResult)result).Url, Is.EqualTo(expected));
            _optionsCache.Verify(cache => cache.TryRemove("magpie-openid-connect"), Times.Once);
        }
    }

    [Test]
    public async Task LoginAsync_RetriesWithoutChallenging_WhenAnotherRequestRebuiltTheOptions()
    {
        // Arrange
        _group.Group.Settings.Add(new Setting { Key = "roleClaim", Value = "roles" });
        _optionsSetup.Configure("magpie-openid-connect", new OpenIdConnectOptions());

        // Act
        var result = await OpenIdConnectEndpointGroup
            .LoginAsync(
                _context,
                _reader,
                _optionsSetup,
                _handlers.Object,
                NullLogger<OpenIdConnectEndpointGroup>.Instance,
                "/library",
                CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That((result as RedirectHttpResult)?.Url, Is.EqualTo("/api/oidc/login?refreshed=1"));
            _authentication.VerifyNoOtherCalls();
        }
    }

    [Test]
    public async Task LoginAsync_RedirectsToLoginFailure_WhenSignInIsDisabled()
    {
        // Arrange
        _group.Group.Settings.Clear();

        // Act
        var result = await OpenIdConnectEndpointGroup
            .LoginAsync(
                _context,
                _reader,
                _optionsSetup,
                _handlers.Object,
                NullLogger<OpenIdConnectEndpointGroup>.Instance,
                "/library",
                CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        Assert.That((result as RedirectHttpResult)?.Url, Is.EqualTo("/login?externalSignIn=failed"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SaveSettingsAsync_InvalidatesOptions_WhenSecretIsSubmitted(bool changed)
    {
        // Arrange
        var patch = new SettingsGroupPatch
        {
            Settings = new DictionaryPatch<string, string, string>
            {
                Update = new Dictionary<string, string> { ["clientSecret"] = "new-secret", ["clientId"] = "magpie" }
            }
        };
        _settings.Setup(settings => settings.PatchExtensionGroupAsync(
                _extensionId,
                "magpie.openid-connect",
                patch,
                new Guid("a3b1f8b0-21a4-4b51-9d5e-0e6c2b9f1a77"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(changed);

        // Act
        var result = await OpenIdConnectEndpointGroup
            .SaveSettingsAsync(
                _settings.Object,
                _optionsSetup,
                patch,
                new AuthenticatedUser(new Guid("a3b1f8b0-21a4-4b51-9d5e-0e6c2b9f1a77"), Role.Admin),
                CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.TypeOf<NoContent>());
            Assert.That(patch.Settings.Update["clientSecret"], Is.EqualTo("new-secret"));
            Assert.That(patch.Settings.Update["clientId"], Is.EqualTo("magpie"));
            _optionsCache.Verify(cache => cache.TryRemove("magpie-openid-connect"), Times.Once);
        }
    }
}
