using System.Linq;
using System.Threading.Tasks;

using Magpie.Extensions.Ldap;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Ldap;

[TestFixture]
public sealed class LdapExtensionTests
{
    [TestCase("ldap-settings.js")]
    [TestCase("metadata-settings.html")]
    public async Task GetAssetStreamAsync_ReturnsEmbeddedResource_WhenPageRequestsAsset(string path)
    {
        // Arrange
        var provider = new LdapAdminUiProvider();

        // Act
        using var stream = await provider.GetAssetStreamAsync(path).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stream, Is.Not.Null);
            Assert.That(stream!.Length, Is.GreaterThan(0));
        }
    }

    [Test]
    public async Task GetAssetStreamAsync_RejectsUnknownPath_WhenAssetIsNotDeclared()
    {
        // Arrange
        var provider = new LdapAdminUiProvider();

        // Act
        var stream = await provider.GetAssetStreamAsync("../ldap-settings.js").ConfigureAwait(false);

        // Assert
        Assert.That(stream, Is.Null);
    }

    [Test]
    public void GetSettingsGroups_DeclaresSecretAndAllRoles_WhenConfigurationIsRequested()
    {
        // Arrange
        var provider = new LdapAdminUiProvider();

        // Act
        var schema = provider.GetSettingsGroups().Single().SettingsSchema;

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(schema.Single(field => field.Key == "bindPassword").Secret, Is.True);
            Assert.That(schema.Single(field => field.Key == "bindPassword").ProtectAtRest, Is.True);
            Assert.That(schema.Select(field => field.Key), Does.Contain("viewerFilter"));
            Assert.That(schema.Select(field => field.Key), Does.Contain("requesterFilter"));
            Assert.That(schema.Select(field => field.Key), Does.Contain("managerFilter"));
            Assert.That(schema.Select(field => field.Key), Does.Contain("adminFilter"));
        }
    }
}
