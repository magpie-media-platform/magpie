using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Deluge;
using Magpie.Sdk.Http;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Services;

using Microsoft.Extensions.DependencyInjection;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Deluge;

[TestFixture]
public class DelugeExtensionTests
{
    private static readonly Guid ExpectedExtensionId = new("6D1C1690-8B5E-41C4-B435-50A41714C01E");

    [Test]
    public void DelugeExtension_Identity_WhenCreated()
    {
        // Arrange

        // Act
        var extension = new DelugeExtension();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(extension.Id, Is.EqualTo(ExpectedExtensionId));
            Assert.That(extension.Name, Is.EqualTo("Deluge"));
        }
    }

    [TestCase("password", "second")]
    [TestCase("host", "https://gateway.test/other")]
    public async Task TestConnectionAsync_SeparatesCooldownScopes_WhenAccountOrPathChanges(string key, string value)
    {
        // Arrange
        var login = new HttpResponseMessage
        {
            Content = new StringContent("""{"result":true,"error":null,"id":1}""")
        };
        login.Headers.Add("Set-Cookie", "_session_id=first; Path=/");
        var cooldown = new Mock<IUpstreamCooldown>(MockBehavior.Strict);
        cooldown.SetupSequence(gate => gate.SendAsync(
                It.IsAny<HttpRequestMessage>(),
                It.IsAny<string?>(),
                It.IsAny<Func<CancellationToken, Task<HttpResponseMessage>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(login)
            .ReturnsAsync(new HttpResponseMessage
            {
                Content = new StringContent("""{"result":true,"error":null,"id":2}""")
            })
            .ReturnsAsync(new HttpResponseMessage
            {
                Content = new StringContent("""{"result":[["host","localhost",58846]],"error":null,"id":3}""")
            })
            .ReturnsAsync(new HttpResponseMessage
            {
                Content = new StringContent("""{"result":"2.1.1","error":null,"id":4}""")
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var services = new ServiceCollection();
        services.AddSingleton(cooldown.Object);
        services.AddSingleton(Mock.Of<IIndexerService>());
        new DelugeExtension().RegisterServices(services);
        using var provider = services.BuildServiceProvider();
        var integration = provider.GetRequiredService<IDownloadClientIntegration>();
        var settings = new Dictionary<string, string>
        {
            ["host"] = "https://gateway.test/client",
            ["password"] = "first"
        };

        // Act
        var first = await integration.TestConnectionAsync(settings).ConfigureAwait(false);
        settings[key] = value;
        var second = await integration.TestConnectionAsync(settings).ConfigureAwait(false);

        // Assert
        var scope = cooldown.Invocations[0].Arguments[1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Success, Is.True);
            Assert.That(second.Success, Is.False);
            Assert.That(scope, Is.Not.Null);
            Assert.That(cooldown.Invocations[1].Arguments[1], Is.EqualTo(scope));
            Assert.That(cooldown.Invocations[2].Arguments[1], Is.EqualTo(scope));
            Assert.That(cooldown.Invocations[3].Arguments[1], Is.EqualTo(scope));
            Assert.That(cooldown.Invocations[4].Arguments[1], Is.Not.Null.And.Not.EqualTo(scope));
        }
    }

    [Test]
    public void RegisterServices_RegistersDownloadClientIntegration_WhenInvoked()
    {
        // Arrange
        var services = new ServiceCollection();
        var extension = new DelugeExtension();

        // Act
        extension.RegisterServices(services);

        // Assert
        Assert.That(services, Has.Some.Matches<ServiceDescriptor>(descriptor =>
            descriptor.ServiceType == typeof(IDownloadClientIntegration) &&
            descriptor.ImplementationType == typeof(DelugeDownloadClientIntegration) &&
            descriptor.Lifetime == ServiceLifetime.Scoped));
    }
}
