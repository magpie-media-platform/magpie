using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Ldap;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Patch;
using Magpie.Sdk.Api;
using Magpie.Sdk.Security;
using Magpie.Sdk.Services;

using Microsoft.AspNetCore.Http.HttpResults;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Ldap;

[TestFixture]
public sealed class LdapSettingsEndpointGroupTests
{
    private Mock<ISettingsService> _settings = null!;
    private Mock<IDataProtectionProvider> _protector = null!;
    private AuthenticatedUser _user = null!;

    [SetUp]
    public void SetUp()
    {
        _user = new AuthenticatedUser(new Guid("6ddf5ee7-84ef-407e-aa33-8da3a3c5e4ec"), Role.Admin);
        _settings = new Mock<ISettingsService>();
        _settings.Setup(service => service.PatchExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            It.IsAny<SettingsGroupPatch>(),
            _user.Id,
            It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _protector = new Mock<IDataProtectionProvider>();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SaveAsync_PreservesPasswordWhitespace_WhenPasswordIsAddedOrUpdated(bool adding)
    {
        // Arrange
        var values = new Dictionary<string, string> { ["bindPassword"] = " bind-password " };
        var patch = new SettingsGroupPatch
        {
            Settings = new DictionaryPatch<string, string, string>
            {
                Add = adding ? values : null,
                Update = adding ? null : values
            }
        };

        // Act
        var result = await LdapSettingsEndpointGroup.SaveAsync(
            _settings.Object,
            patch,
            _user,
            CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.InstanceOf<Ok<LdapSaveResult>>());
            _settings.Verify(service => service.PatchExtensionGroupAsync(
                LdapExtension.ExtensionId,
                LdapExtension.GroupName,
                It.Is<SettingsGroupPatch>(value =>
                    (value.Settings.Add ?? value.Settings.Update)!["bindPassword"] == " bind-password "),
                _user.Id,
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task SaveAsync_PreservesRemoval_WhenPasswordIsCleared()
    {
        // Arrange
        var patch = new SettingsGroupPatch
        {
            Settings = new DictionaryPatch<string, string, string> { Remove = ["bindPassword"] }
        };

        // Act
        await LdapSettingsEndpointGroup.SaveAsync(
            _settings.Object,
            patch,
            _user,
            CancellationToken.None).ConfigureAwait(false);

        // Assert
        _settings.Verify(
            service => service.PatchExtensionGroupAsync(
                LdapExtension.ExtensionId,
                LdapExtension.GroupName,
                It.Is<SettingsGroupPatch>(value => value.Settings.Remove == patch.Settings.Remove),
                _user.Id,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestCase("true", "abc", "The LDAP port must be a number from 1 to 65535.")]
    [TestCase("true", "636", null)]
    [TestCase("false", "abc", null)]
    public async Task SaveAsync_ReportsTheProblem_WhenEnabledSettingsCannotWork(
        string enabled,
        string port,
        string? expectedProblem)
    {
        // Arrange
        var group = new SettingsGroup
        {
            Name = LdapExtension.GroupName,
            Settings =
            {
                new Setting { Key = "enabled", Value = enabled },
                new Setting { Key = "host", Value = "ldap.example.test" },
                new Setting { Key = "port", Value = port },
                new Setting { Key = "bindDn", Value = "cn=reader,dc=example,dc=test" },
                new Setting { Key = "bindPassword", Value = "encrypted-password" },
                new Setting { Key = "baseDn", Value = "dc=example,dc=test" }
            }
        };
        _settings.Setup(service => service.GetExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            It.IsAny<CancellationToken>())).ReturnsAsync(new SettingsGroupDetail { Group = group });

        // Act
        var result = await LdapSettingsEndpointGroup.SaveAsync(
            _settings.Object,
            new SettingsGroupPatch(),
            _user,
            CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(((Ok<LdapSaveResult>)result).Value!.Problem, Is.EqualTo(expectedProblem));
    }

    [Test]
    public async Task LoadEnabledAsync_SkipsInvalidSettings_WhenDisabled()
    {
        // Arrange
        var group = new SettingsGroup
        {
            Name = LdapExtension.GroupName,
            Settings =
            {
                new Setting { Key = "enabled", Value = "0" },
                new Setting { Key = "port", Value = "invalid" },
                new Setting { Key = "bindPassword", Value = "old-password" }
            }
        };
        _settings.Setup(service => service.GetExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            It.IsAny<CancellationToken>())).ReturnsAsync(new SettingsGroupDetail { Group = group });

        // Act
        var settings = await LdapSettings.LoadEnabledAsync(
            _settings.Object,
            _protector.Object,
            CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(settings, Is.Null);
    }

    [Test]
    public void LoadEnabledAsync_RejectsPassword_WhenStoredValueIsPlainText()
    {
        // Arrange
        var group = new SettingsGroup
        {
            Name = LdapExtension.GroupName,
            Settings =
            {
                new Setting { Key = "enabled", Value = "true" },
                new Setting { Key = "bindPassword", Value = "plain-password" }
            }
        };
        _settings.Setup(service => service.GetExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            It.IsAny<CancellationToken>())).ReturnsAsync(new SettingsGroupDetail { Group = group });

        // Act
        var load = () => LdapSettings.LoadEnabledAsync(
            _settings.Object,
            _protector.Object,
            CancellationToken.None);

        // Assert
        Assert.That(load, Throws.InvalidOperationException);
    }

    [Test]
    public async Task LoadEnabledAsync_DecryptsPassword_WhenStoredValueIsProtected()
    {
        // Arrange
        var keyId = "key-id";
        _protector.Setup(protector => protector.TryGetKeyId("encrypted-password", out keyId)).Returns(true);
        _protector.Setup(protector => protector.Unprotect("encrypted-password")).Returns(" bind-password ");
        var group = new SettingsGroup
        {
            Name = LdapExtension.GroupName,
            Settings =
            {
                new Setting { Key = "enabled", Value = "1" },
                new Setting { Key = "autoRegister", Value = "0" },
                new Setting { Key = "bindPassword", Value = "encrypted-password" }
            }
        };
        _settings.Setup(service => service.GetExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            It.IsAny<CancellationToken>())).ReturnsAsync(new SettingsGroupDetail { Group = group });

        // Act
        var settings = await LdapSettings.LoadEnabledAsync(
            _settings.Object,
            _protector.Object,
            CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings?.BindPassword, Is.EqualTo(" bind-password "));
            Assert.That(settings?.AutoRegister, Is.False);
        }
    }

    [Test]
    public async Task SaveAsync_ReturnsSuccess_WhenStoredValuesAreUnchanged()
    {
        // Arrange
        _settings.Setup(service => service.PatchExtensionGroupAsync(
            LdapExtension.ExtensionId,
            LdapExtension.GroupName,
            It.IsAny<SettingsGroupPatch>(),
            _user.Id,
            It.IsAny<CancellationToken>())).ReturnsAsync(false);

        // Act
        var result = await LdapSettingsEndpointGroup.SaveAsync(
            _settings.Object,
            new SettingsGroupPatch(),
            _user,
            CancellationToken.None).ConfigureAwait(false);

        // Assert
        Assert.That(result, Is.InstanceOf<Ok<LdapSaveResult>>());
    }
}
