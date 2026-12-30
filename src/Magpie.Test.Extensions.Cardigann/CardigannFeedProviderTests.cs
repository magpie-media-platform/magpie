using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Extensions.Cardigann;
using Magpie.Extensions.Cardigann.Engine;
using Magpie.Extensions.Cardigann.Git;
using Magpie.Models.Data;
using Magpie.Sdk.Services;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Extensions.Cardigann;

[TestFixture]
public sealed class CardigannFeedProviderTests
{
    private const string ValidDefinition =
        """
        id: first
        name: First
        links: [https://tracker.test/]
        search:
          paths:
            - path: /search
          rows:
            selector: tr.row
        """;

    private Dictionary<string, string> _files = null!;
    private List<Indexer> _stored = null!;
    private IndexerFeed _feed = null!;
    private CardigannFeedProvider _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _feed = new IndexerFeed { Id = Guid.NewGuid(), ProviderType = "cardigann", Name = "Feed" };
        _files = new Dictionary<string, string> { ["first.yml"] = ValidDefinition };
        _stored = [];
        var source = new Mock<IDefinitionSource>();
        source
            .Setup(value => value.LoadDefinitionsAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(_files);
        var indexerService = new Mock<IIndexerService>();
        indexerService.Setup(service => service.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(_stored);
        var services = new Mock<IServiceProvider>();
        services.Setup(provider => provider.GetService(typeof(IIndexerService))).Returns(indexerService.Object);
        var scope = Mock.Of<IServiceScope>(value => value.ServiceProvider == services.Object);
        _subject = new CardigannFeedProvider(
            source.Object,
            new CardigannLoader(),
            Mock.Of<IServiceScopeFactory>(factory => factory.CreateScope() == scope),
            NullLogger<CardigannFeedProvider>.Instance);
    }

    [TestCase("id: [")]
    [TestCase("id: second")]
    [TestCase("")]
    public async Task SyncAsync_KeepsTheStoredIndexer_WhenItsDefinitionIsInvalid(string invalidDefinition)
    {
        // Arrange
        var second = new Indexer { FeedId = _feed.Id, ProviderType = "second", Name = "Second" };
        _stored.Add(second);
        _files["second.yml"] = invalidDefinition;

        // Act
        var indexers = (await _subject.SyncAsync(_feed).ConfigureAwait(false)).ToList();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(indexers.Select(indexer => indexer.ProviderType), Is.EqualTo(["first", "second"]));
            Assert.That(indexers[1], Is.SameAs(second));
        }
    }

    [Test]
    public async Task SyncAsync_OmitsTheStoredIndexer_WhenTheFeedNoLongerContainsItsDefinition()
    {
        // Arrange
        _stored.Add(new Indexer { FeedId = _feed.Id, ProviderType = "removed", Name = "Removed" });
        _files["second.yml"] = "id: [";

        // Act
        var indexers = await _subject.SyncAsync(_feed).ConfigureAwait(false);

        // Assert
        Assert.That(indexers.Select(indexer => indexer.ProviderType), Is.EqualTo(["first"]));
    }

    [Test]
    public async Task SyncAsync_OmitsTheIndexerOfAnotherFeed_WhenTheDefinitionIsInvalid()
    {
        // Arrange
        _stored.Add(new Indexer { FeedId = Guid.NewGuid(), ProviderType = "second", Name = "Second" });
        _files["second.yml"] = "id: [";

        // Act
        var indexers = await _subject.SyncAsync(_feed).ConfigureAwait(false);

        // Assert
        Assert.That(indexers.Select(indexer => indexer.ProviderType), Is.EqualTo(["first"]));
    }
}
