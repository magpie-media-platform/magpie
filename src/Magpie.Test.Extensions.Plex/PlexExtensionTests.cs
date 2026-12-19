using System;
using System.Collections.Generic;
using System.Linq;

using Magpie.Extensions.Plex;

using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Plex;

[TestFixture]
public class PlexExtensionTests
{
    private static readonly Guid ExpectedExtensionId = new("7F442FE8-6807-48CF-ADB3-D09BD56B1B70");

    [Test]
    public void Identity_ReturnsStableValue_WhenRead()
    {
        // Arrange

        // Act
        var extension = new PlexExtension();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(extension.Id, Is.EqualTo(ExpectedExtensionId));
            Assert.That(extension.Name, Is.EqualTo("Plex"));
        }
    }

    [Test]
    public void MapEndpoints_RegistersProviderScopedEndpointName_WhenMapped()
    {
        // Arrange
        var dataSources = new List<EndpointDataSource>();
        var services = new ServiceCollection().AddLogging().AddRouting().BuildServiceProvider();
        var builder = new Mock<IEndpointRouteBuilder>();
        builder.SetupGet(b => b.DataSources).Returns(dataSources);
        builder.SetupGet(b => b.ServiceProvider).Returns(services);
        var group = new PlexLibrariesEndpointGroup();

        // Act
        group.MapEndpoints(builder.Object);

        // Assert
        var endpointName = dataSources.Single().Endpoints.Single().Metadata.GetMetadata<IEndpointNameMetadata>();
        Assert.That(endpointName?.EndpointName, Is.EqualTo("ListPlexLibrariesAsync"));
    }
}
