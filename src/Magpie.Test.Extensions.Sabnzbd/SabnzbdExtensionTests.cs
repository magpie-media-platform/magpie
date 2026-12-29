using System;
using System.Linq;

using Magpie.Extensions.Sabnzbd;
using Magpie.Sdk.Diagnostics;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Services;

using Microsoft.Extensions.DependencyInjection;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Sabnzbd;

[TestFixture]
public sealed class SabnzbdExtensionTests
{
    private readonly SabnzbdExtension _extension = new();

    [Test]
    public void Properties_MatchExpectedMetadata_WhenConstructed()
    {
        // Arrange
        var expectedId = new Guid("B3A0904F-C004-4F1E-BD4A-32AA9E9B3D72");

        // Act
        var id = _extension.Id;
        var name = _extension.Name;

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(id, Is.EqualTo(expectedId));
            Assert.That(name, Is.EqualTo("SABnzbd"));
        }
    }

    [Test]
    public void RegisterServices_RegistersExpectedServices_WhenCalled()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Mock.Of<IIndexerService>());

        // Act
        _extension.RegisterServices(services);
        using var provider = services.BuildServiceProvider();
        var downloadClients = provider.GetServices<IDownloadClientIntegration>().ToList();
        var diagnostics = provider.GetServices<IDiagnosticCheck>().ToList();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(downloadClients, Has.Count.EqualTo(1));
            Assert.That(downloadClients[0].ProviderType, Is.EqualTo("sabnzbd"));
            Assert.That(diagnostics, Has.Count.EqualTo(1));
            Assert.That(diagnostics[0], Is.InstanceOf<SabnzbdCategoryDiagnostic>());
        }
    }
}
