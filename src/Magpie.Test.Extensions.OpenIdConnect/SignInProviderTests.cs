using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.OpenIdConnect;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Sdk.Auth;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.OpenIdConnect;

[TestFixture]
public sealed class SignInProviderTests
{
    private SettingsGroupDetail _group = null!;
    private Mock<IOptionsMonitorCache<OpenIdConnectOptions>> _optionsCache = null!;
    private ServiceProvider _services = null!;
    private OpenIdConnectOptionsSetup _optionsSetup = null!;
    private OpenIdConnectOptions _options = null!;
    private SignInProvider _subject = null!;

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
                    new Setting { Key = "displayName", Value = "Authelia" },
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
        var monitor = new Mock<IOptionsMonitor<OpenIdConnectOptions>>();
        monitor.Setup(options => options.Get("magpie-openid-connect")).Returns(() => _options);
        _subject = new SignInProvider(
            new SettingsReader(settings.Object, protector.Object),
            monitor.Object,
            _optionsSetup);
    }

    [TearDown]
    public void TearDown()
    {
        _services.Dispose();
    }

    [Test]
    public async Task ListSignInsAsync_ReturnsLoginEntryWithoutRebuildingOptions_WhenSettingsAreUnchanged()
    {
        // Act
        var signIns = await _subject.ListSignInsAsync().ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                signIns,
                Is.EqualTo([new ExternalSignIn { Name = "Authelia", Path = "/api/oidc/login" }]));
            _optionsCache.Verify(cache => cache.TryRemove(It.IsAny<string>()), Times.Never);
        }
    }

    [TestCase("enabled", "false")]
    [TestCase("clientSecret", "plain-secret")]
    [TestCase("authority", "http://auth.example.test")]
    public async Task ListSignInsAsync_ReturnsNoEntryAndRebuildsOptionsOnce_WhenSettingsBecomeUnusable(
        string key,
        string value)
    {
        // Arrange
        _group.Group.Settings.Single(setting => setting.Key == key).Value = value;

        // Act
        var signIns = await _subject.ListSignInsAsync().ConfigureAwait(false);
        _options = new OpenIdConnectOptions();
        _optionsSetup.Configure("magpie-openid-connect", _options);
        var repeated = await _subject.ListSignInsAsync().ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(signIns, Is.Empty);
            Assert.That(repeated, Is.Empty);
            _optionsCache.Verify(cache => cache.TryRemove("magpie-openid-connect"), Times.Once);
        }
    }
}
