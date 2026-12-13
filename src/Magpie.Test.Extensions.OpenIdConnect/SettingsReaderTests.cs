using System;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.OpenIdConnect;
using Magpie.Models;
using Magpie.Models.Data;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.OpenIdConnect;

[TestFixture]
public sealed class SettingsReaderTests
{
    private readonly Guid _extensionId = new("bd62432c-3a87-4ea6-9ef6-08b109d52377");
    private Mock<ISettingsService> _settings = null!;
    private Mock<IDataProtectionProvider> _protector = null!;
    private SettingsReader _subject = null!;

    [SetUp]
    public void SetUp()
    {
        var keyId = "key-1";
        _settings = new Mock<ISettingsService>();
        _protector = new Mock<IDataProtectionProvider>();
        _protector.Setup(protector => protector.TryGetKeyId("protected:client-secret", out keyId)).Returns(true);
        _protector.Setup(protector => protector.Unprotect("protected:client-secret")).Returns("client-secret");
        _subject = new SettingsReader(_settings.Object, _protector.Object);
    }

    [Test]
    public async Task ReadAsync_UnprotectsClientSecret_WhenSecretIsStoredProtected()
    {
        // Arrange
        _settings.Setup(settings => settings.GetExtensionGroupAsync(
                _extensionId,
                "magpie.openid-connect",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SettingsGroupDetail
            {
                Group = new SettingsGroup
                {
                    Name = "magpie.openid-connect",
                    Settings =
                    {
                        new Setting { Key = "enabled", Value = "true" },
                        new Setting { Key = "authority", Value = " https://auth.example.test/ " },
                        new Setting { Key = "clientId", Value = "magpie" },
                        new Setting { Key = "clientSecret", Value = "protected:client-secret" },
                        new Setting { Key = "adminValues", Value = "admins" },
                        new Setting { Key = "autoRegister", Value = "false" }
                    }
                }
            });

        // Act
        var settings = await _subject.ReadAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(settings, Is.EqualTo(new OpenIdConnectSettings
        {
            Enabled = true,
            DisplayName = "OpenID Connect",
            Authority = "https://auth.example.test",
            ClientId = "magpie",
            ClientSecret = "client-secret",
            Scopes = "openid profile email groups",
            UsernameClaim = "preferred_username",
            EmailClaim = "email",
            RoleClaim = "groups",
            RequesterValues = string.Empty,
            ManagerValues = string.Empty,
            AdminValues = "admins",
            AutoRegister = false
        }));
    }

    [Test]
    public async Task ReadAsync_ReturnsDisabledDefaults_WhenGroupIsMissing()
    {
        // Act
        var settings = await _subject.ReadAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.IsUsable, Is.False);
            Assert.That(settings.AutoRegister, Is.True);
            Assert.That(settings.UsernameClaim, Is.EqualTo("preferred_username"));
            Assert.That(settings.EmailClaim, Is.EqualTo("email"));
            Assert.That(settings.RoleClaim, Is.EqualTo("groups"));
        }
    }

    [Test]
    public async Task ReadAsync_KeepsEmptyEmailClaim_WhenEmptyValueIsStored()
    {
        // Arrange
        _settings.Setup(settings => settings.GetExtensionGroupAsync(
                _extensionId,
                "magpie.openid-connect",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SettingsGroupDetail
            {
                Group = new SettingsGroup
                {
                    Name = "magpie.openid-connect",
                    Settings = { new Setting { Key = "emailClaim", Value = string.Empty } }
                }
            });

        // Act
        var settings = await _subject.ReadAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(settings.EmailClaim, Is.Empty);
    }

    [TestCase(
        "plain-secret",
        "The stored client secret is not encrypted. Save it again on the OpenID Connect page.")]
    [TestCase(
        "protected:lost-key",
        "The stored client secret cannot be decrypted. Save it again on the OpenID Connect page.")]
    public async Task ReadAsync_RejectsClientSecret_WhenSecretIsNotUsablyProtected(
        string stored,
        string expectedProblem)
    {
        // Arrange
        var keyId = "key-2";
        _protector.Setup(protector => protector.TryGetKeyId("protected:lost-key", out keyId)).Returns(true);
        _protector.Setup(protector => protector.Unprotect("protected:lost-key"))
            .Throws(new InvalidOperationException("No data protection key is available for key id key-2."));
        _settings.Setup(settings => settings.GetExtensionGroupAsync(
                _extensionId,
                "magpie.openid-connect",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SettingsGroupDetail
            {
                Group = new SettingsGroup
                {
                    Name = "magpie.openid-connect",
                    Settings =
                    {
                        new Setting { Key = "enabled", Value = "true" },
                        new Setting { Key = "authority", Value = "https://auth.example.test" },
                        new Setting { Key = "clientId", Value = "magpie" },
                        new Setting { Key = "clientSecret", Value = stored }
                    }
                }
            });

        // Act
        var settings = await _subject.ReadAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.ClientSecret, Is.Empty);
            Assert.That(settings.SecretProblem, Is.EqualTo(expectedProblem));
            Assert.That(settings.IsUsable, Is.False);
        }
    }

    [TestCase("True", "FALSE", true, false)]
    [TestCase("true", "false", true, false)]
    [TestCase("FALSE", "True", false, true)]
    [TestCase("1", "0", true, false)]
    [TestCase("0", "1", false, true)]
    [TestCase("yes", "no", false, false)]
    [TestCase("true", "flase", true, false)]
    [TestCase("true", "", true, false)]
    public async Task ReadAsync_ParsesBooleansIgnoringCase_WhenWrittenThroughGenericSettings(
        string enabled,
        string autoRegister,
        bool expectedEnabled,
        bool expectedAutoRegister)
    {
        // Arrange
        _settings.Setup(settings => settings.GetExtensionGroupAsync(
                _extensionId,
                "magpie.openid-connect",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SettingsGroupDetail
            {
                Group = new SettingsGroup
                {
                    Name = "magpie.openid-connect",
                    Settings =
                    {
                        new Setting { Key = "enabled", Value = enabled },
                        new Setting { Key = "autoRegister", Value = autoRegister }
                    }
                }
            });

        // Act
        var settings = await _subject.ReadAsync(CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.Enabled, Is.EqualTo(expectedEnabled));
            Assert.That(settings.AutoRegister, Is.EqualTo(expectedAutoRegister));
        }
    }
}
