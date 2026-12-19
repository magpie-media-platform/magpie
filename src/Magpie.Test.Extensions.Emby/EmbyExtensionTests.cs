using System;
using System.Collections.Generic;
using System.Linq;

using Magpie.Extensions.Emby;

using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Emby;

[TestFixture]
public class EmbyExtensionTests
{
    private static readonly Guid ExpectedExtensionId = new("A2DFB3D7-A8A6-48EA-9578-8717FDFED0A9");

    [Test]
    public void Identity_ReturnsStableValue_WhenRead()
    {
        // Arrange

        // Act
        var extension = new EmbyExtension();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(extension.Id, Is.EqualTo(ExpectedExtensionId));
            Assert.That(extension.Name, Is.EqualTo("Emby"));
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
        var group = new EmbyLibrariesEndpointGroup();

        // Act
        group.MapEndpoints(builder.Object);

        // Assert
        var endpointName = dataSources.Single().Endpoints.Single().Metadata.GetMetadata<IEndpointNameMetadata>();
        Assert.That(endpointName?.EndpointName, Is.EqualTo("ListEmbyLibrariesAsync"));
    }
}
