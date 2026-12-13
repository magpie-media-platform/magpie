using System;
using System.Net.Http;
using System.Threading;

using Magpie.Extensions.OpenIdConnect;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.OpenIdConnect;

[TestFixture]
public sealed class OpenIdConnectOptionsSetupTests
{
    private Mock<ISettingsService> _settings = null!;
    private ServiceProvider _services = null!;
    private OpenIdConnectOptionsSetup _subject = null!;
    private readonly HttpClient _backchannel = new();
    private SettingsGroupDetail _group = null!;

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
                    new Setting { Key = "clientSecret", Value = "protected:client-secret" },
                    new Setting { Key = "scopes", Value = "profile groups" }
                }
            }
        };
        _settings = new Mock<ISettingsService>();
        _settings.Setup(settings => settings.GetExtensionGroupAsync(
                new Guid("bd62432c-3a87-4ea6-9ef6-08b109d52377"),
                "magpie.openid-connect",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _group);
        var keyId = "key-1";
        var protector = new Mock<IDataProtectionProvider>();
        protector.Setup(provider => provider.TryGetKeyId("protected:client-secret", out keyId)).Returns(true);
        protector.Setup(provider => provider.Unprotect("protected:client-secret")).Returns("client-secret");
        _services = new ServiceCollection()
            .AddSingleton(_settings.Object)
            .AddSingleton(protector.Object)
            .AddScoped<SettingsReader>()
            .BuildServiceProvider();
        _subject = new OpenIdConnectOptionsSetup(
            _services.GetRequiredService<IServiceScopeFactory>(),
            protector.Object,
            Mock.Of<IOptionsMonitorCache<OpenIdConnectOptions>>(),
            Mock.Of<IHttpClientFactory>(factory => factory.CreateClient("magpie-openid-connect") == _backchannel),
            NullLogger<OpenIdConnectOptionsSetup>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _services.Dispose();
    }

    [Test]
    public void Configure_UsesCodeFlowWithPkce_WhenSettingsAreUsable()
    {
        // Arrange
        var options = new OpenIdConnectOptions();

        // Act
        _subject.Configure("magpie-openid-connect", options);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.Authority, Is.EqualTo("https://auth.example.test"));
            Assert.That(options.ClientId, Is.EqualTo("magpie"));
            Assert.That(options.ClientSecret, Is.EqualTo("client-secret"));
            Assert.That(options.Backchannel, Is.SameAs(_backchannel));
            Assert.That(options.ResponseType, Is.EqualTo("code"));
            Assert.That(options.ResponseMode, Is.EqualTo("form_post"));
            Assert.That(options.UsePkce, Is.True);
            Assert.That(options.SaveTokens, Is.False);
            Assert.That(options.GetClaimsFromUserInfoEndpoint, Is.True);
            Assert.That(options.Scope, Is.EquivalentTo(["profile", "groups", "openid"]));
            Assert.That(options.CallbackPath, Is.EqualTo(new PathString("/api/oidc/callback")));
            Assert.That(options.RemoteSignOutPath.HasValue, Is.False);
            Assert.That(options.SignedOutCallbackPath.HasValue, Is.False);
            Assert.That(options.Configuration, Is.Null);
            Assert.That(_subject.GetSettings(options)?.IsUsable, Is.True);
        }
    }

    [Test]
    public void Configure_UsesOfflineOptions_WhenSettingsAreNotUsable()
    {
        // Arrange
        _group.Group.Settings.Clear();
        var options = new OpenIdConnectOptions();

        // Act
        _subject.Configure("magpie-openid-connect", options);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.Authority, Is.Null);
            Assert.That(options.ClientId, Is.EqualTo("openid-connect"));
            Assert.That(options.Configuration, Is.Not.Null);
            Assert.That(_subject.GetSettings(options)?.IsUsable, Is.False);
        }
    }

    [Test]
    public void Configure_UsesOfflineOptions_WhenSettingsDoNotLoad()
    {
        // Arrange
        _settings.Setup(settings => settings.GetExtensionGroupAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));
        var options = new OpenIdConnectOptions();

        // Act
        _subject.Configure("magpie-openid-connect", options);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_subject.GetSettings(options), Is.Null);
            Assert.That(options.Configuration, Is.Not.Null);
        }
    }

    [Test]
    public void Configure_LeavesOptionsUnchanged_WhenSchemeBelongsToAnotherHandler()
    {
        // Arrange
        var options = new OpenIdConnectOptions();

        // Act
        _subject.Configure("other", options);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(options.ClientId, Is.Null);
            Assert.That(_subject.GetSettings(options), Is.Null);
        }
    }
}
