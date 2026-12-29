using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Newznab;
using Magpie.Sdk.Http;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Releases;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

using RichardSzalay.MockHttp;

namespace Magpie.Test.Extensions.Newznab;

[TestFixture]
public class NewznabExtensionTests
{
    private static readonly Guid ExpectedExtensionId = new("67B82EE8-F465-4B9B-8FE0-7D6D3A0A2B4C");

    [Test]
    public void NewznabExtension_Identity_WhenCreated()
    {
        // Arrange

        // Act
        var extension = new NewznabExtension();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(extension.Id, Is.EqualTo(ExpectedExtensionId));
            Assert.That(extension.Name, Is.EqualTo("Newznab"));
        }
    }

    [Test]
    public async Task RegisterServices_KeepsTheKeyOutOfTheLog_WhenDownloadPathContainsIt()
    {
        // Arrange
        var log = new Mock<ILoggerProvider>();
        log.Setup(provider => provider.CreateLogger(It.IsAny<string>())).Returns(NullLogger.Instance);
        var handler = new MockHttpMessageHandler();
        handler.When("*").Respond("application/x-nzb", "<nzb/>");
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(log.Object));
        services.AddSingleton(new HttpOptions());
        new NewznabExtension().RegisterServices(services);
        services.AddHttpClient(nameof(INewznabClient)).ConfigurePrimaryHttpMessageHandler(() => handler);
        using var provider = services.BuildServiceProvider();
        var client = provider.GetRequiredService<INewznabClient>();

        // Act
        using var response = await client.GetAsync(
            new Uri("https://site.test/fetch/42/secret"),
            new NewznabSettings(
                new Uri("https://site.test/"),
                "/api",
                "secret",
                new Uri("https://site.test/api")),
            CancellationToken.None).ConfigureAwait(false);

        // Assert
        log.Verify(
            provider => provider.CreateLogger(It.Is<string>(name => name.StartsWith("System.Net.Http.HttpClient"))),
            Times.Never);
    }

    [Test]
    public void RegisterServices_RegistersExpectedServices_WhenCalled()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new HttpOptions());
        var extension = new NewznabExtension();

        // Act
        extension.RegisterServices(services);
        using var provider = services.BuildServiceProvider();
        var indexers = provider.GetServices<IIndexerIntegration>().ToList();
        var comparer = provider.GetService<IReleaseComparer>();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(indexers, Has.Count.EqualTo(13));
            Assert.That(indexers.Any(i => i.ProviderType == "native-newznab"), Is.True);
            Assert.That(indexers.Any(i => i.ProviderType == "native-nzbgeek"), Is.True);
            Assert.That(indexers.Any(i => i.ProviderType == "native-drunkenslug"), Is.True);
            Assert.That(comparer, Is.Not.Null);
            Assert.That(comparer, Is.InstanceOf<NewznabReleaseComparer>());
        }
    }
}
