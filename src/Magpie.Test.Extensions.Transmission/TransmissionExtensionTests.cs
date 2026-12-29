using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Transmission;
using Magpie.Sdk.Http;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Services;

using Microsoft.Extensions.DependencyInjection;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Transmission;

[TestFixture]
public class TransmissionExtensionTests
{
    private static readonly Guid ExpectedExtensionId = new("A8395EA0-150C-4BA1-802A-33AB3693A957");

    [Test]
    public void TransmissionExtension_Identity_WhenCreated()
    {
        // Arrange

        // Act
        var extension = new TransmissionExtension();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(extension.Id, Is.EqualTo(ExpectedExtensionId));
            Assert.That(extension.Name, Is.EqualTo("Transmission"));
        }
    }

    [TestCase("username", "second")]
    [TestCase("host", "https://gateway.test/other")]
    public async Task TestConnectionAsync_SeparatesCooldownScopes_WhenAccountOrPathChanges(string key, string value)
    {
        // Arrange
        var challenge = new HttpResponseMessage(HttpStatusCode.Conflict);
        challenge.Headers.Add("X-Transmission-Session-Id", "session");
        var cooldown = new Mock<IUpstreamCooldown>(MockBehavior.Strict);
        cooldown.SetupSequence(gate => gate.SendAsync(
                It.IsAny<HttpRequestMessage>(),
                It.IsAny<string?>(),
                It.IsAny<Func<CancellationToken, Task<HttpResponseMessage>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge)
            .ReturnsAsync(new HttpResponseMessage
            {
                Content = new StringContent("""{"result":"success","arguments":{"version":"4.0.5"}}""")
            })
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var services = new ServiceCollection();
        services.AddSingleton(cooldown.Object);
        services.AddSingleton(Mock.Of<IIndexerService>());
        new TransmissionExtension().RegisterServices(services);
        using var provider = services.BuildServiceProvider();
        var integration = provider.GetRequiredService<IDownloadClientIntegration>();
        var settings = new Dictionary<string, string>
        {
            ["host"] = "https://gateway.test/client",
            ["username"] = "first",
            ["password"] = "secret"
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
            Assert.That(cooldown.Invocations[2].Arguments[1], Is.Not.Null.And.Not.EqualTo(scope));
        }
    }

    [Test]
    public void RegisterServices_RegistersDownloadClientIntegration_WhenInvoked()
    {
        // Arrange
        var services = new ServiceCollection();
        var extension = new TransmissionExtension();

        // Act
        extension.RegisterServices(services);

        // Assert
        Assert.That(services, Has.Some.Matches<ServiceDescriptor>(descriptor =>
            descriptor.ServiceType == typeof(IDownloadClientIntegration) &&
            descriptor.ImplementationType == typeof(TransmissionDownloadClientIntegration) &&
            descriptor.Lifetime == ServiceLifetime.Scoped));
    }
}
