using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Releases;
using Magpie.Abstractions.Repositories;
using Magpie.Core;
using Magpie.Core.Caching;
using Magpie.Core.Config;
using Magpie.Core.Releases;
using Magpie.Models;
using Magpie.Models.Api;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Paging;
using Magpie.Sdk.Caching;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core;

[TestFixture]
public sealed class IndexerServiceTests
{
    private Mock<IIndexerRepository> _indexerRepository = null!;
    private Mock<IIndexerConnectionRepository> _indexerConnectionRepository = null!;
    private Mock<IIndexerFeedRepository> _indexerFeedRepository = null!;
    private Mock<ITransactionManager> _transactionManager = null!;
    private Mock<IRuntimeIndexerIntegrationFactory> _runtimeIndexerFactory = null!;
    private IIndexerService _subject = null!;
    private IIndexerService _feedSubject = null!;
    private Guid _userId;

    [SetUp]
    public void SetUp()
    {
        _userId = Guid.NewGuid();

        _indexerRepository = new Mock<IIndexerRepository> { CallBase = true };
        _indexerRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _indexerRepository
            .Setup(repository => repository.QueryAsync(
                It.IsAny<IndexerQuery>(),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<Indexer>());
        _indexerRepository
            .Setup(repository => repository.CreateAsync(
                It.IsAny<Indexer>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Indexer indexer, Guid? _, CancellationToken _) => indexer);
        _indexerRepository
            .Setup(repository => repository.UpdateAsync(
                It.IsAny<Indexer>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _indexerRepository
            .Setup(repository => repository.PatchAsync(
                It.IsAny<IndexerPatch>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _indexerRepository
            .Setup(repository => repository.DeleteAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _indexerConnectionRepository = new Mock<IIndexerConnectionRepository> { CallBase = true };
        _indexerConnectionRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _indexerRepository
            .Setup(repository => repository.CreateConnectionAsync(
                It.IsAny<IndexerConnection>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((IndexerConnection connection, Guid? _, CancellationToken _) => connection);
        _indexerConnectionRepository
            .Setup(repository => repository.QueryAsync(
                It.IsAny<IndexerConnectionQuery>(),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<IndexerConnection>());
        _indexerRepository
            .Setup(repository => repository.DeleteConnectionAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _indexerRepository
            .Setup(repository => repository.PatchConnectionAsync(
                It.IsAny<IndexerConnectionPatch>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _indexerFeedRepository = new Mock<IIndexerFeedRepository> { CallBase = true };
        _indexerFeedRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _indexerFeedRepository
            .Setup(repository => repository.DeleteAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _transactionManager = new Mock<ITransactionManager>();
        _transactionManager
            .Setup(manager => manager.ExecuteWithTransactionAsync(
                It.IsAny<Func<CancellationToken, Task>>(),
                It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task> operation, CancellationToken cancellationToken) =>
                operation(cancellationToken));
        _transactionManager
            .Setup(manager => manager.ExecuteWithTransactionAsync(
                It.IsAny<Func<CancellationToken, Task<bool>>>(),
                It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<bool>> operation, CancellationToken cancellationToken) =>
                operation(cancellationToken));
        _transactionManager
            .Setup(manager => manager.ExecuteWithTransactionAsync(
                It.IsAny<Func<CancellationToken, Task<(Indexer, IndexerConnection)>>>(),
                It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<(Indexer, IndexerConnection)>> operation,
                CancellationToken cancellationToken) => operation(cancellationToken));

        var indexerA = new Mock<IIndexerIntegration>();
        indexerA.SetupGet(integration => integration.ProviderType).Returns("provider-a");
        indexerA
            .Setup(integration => integration.TestConnectionAsync(
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConfigurationTestResult { Success = true, Message = "Connected." });
        var indexerZ = new Mock<IIndexerIntegration>();
        indexerZ.SetupGet(integration => integration.ProviderType).Returns("provider-z");
        var runtimeIndexer = new Mock<IIndexerIntegration>();
        runtimeIndexer.SetupGet(integration => integration.ProviderType).Returns("runtime-provider");
        _runtimeIndexerFactory = new Mock<IRuntimeIndexerIntegrationFactory>();
        _runtimeIndexerFactory.SetupGet(factory => factory.DefinitionType).Returns("cardigann");
        _runtimeIndexerFactory
            .Setup(factory => factory.Create(It.Is<Indexer>(indexer =>
                indexer.DefinitionType == "cardigann")))
            .Returns(runtimeIndexer.Object);

        _subject = new IndexerService(
            _indexerRepository.Object,
            _indexerConnectionRepository.Object,
            _indexerFeedRepository.Object,
            Mock.Of<IContentHierarchyItemRepository>(),
            Mock.Of<IReleaseRepository>(),
            Mock.Of<IReleaseScopeRepository>(),
            [indexerZ.Object, indexerA.Object],
            [_runtimeIndexerFactory.Object],
            [],
            Mock.Of<ISettingsService>(),
            _transactionManager.Object,
            Mock.Of<IEventBus>(),
            Mock.Of<IReleaseSearchQueryExecutor>(),
            TimeProvider.System,
            NullLogger<IndexerService>.Instance);
        _feedSubject = _subject;
    }

    [Test]
    public async Task CreateAsync_ReturnsIndexer_WhenProviderTypeIsAvailable()
    {
        // Arrange
        var create = new IndexerCreate { ProviderType = "provider-a", Name = "Indexer" };

        // Act
        var result = await _subject.CreateAsync(create, null).ConfigureAwait(false);

        // Assert
        Assert.That(result.ProviderType, Is.EqualTo("provider-a"));
    }

    [Test]
    public async Task CreateAsync_ReturnsIndexer_WhenProviderTypeIsRuntimeFactory()
    {
        // Arrange
        var create = new IndexerCreate { ProviderType = "cardigann", Name = "Indexer" };

        // Act
        var result = await _subject.CreateAsync(create, null).ConfigureAwait(false);

        // Assert
        Assert.That(result.ProviderType, Is.EqualTo("cardigann"));
    }

    [Test]
    public void CreateAsync_RejectsNullName_WhenNameIsExplicitlyNull()
    {
        // Arrange
        var create = new IndexerCreate { ProviderType = "provider-a", Name = null! };

        // Act
        var exception = Assert.ThrowsAsync<ArgumentNullException>(() => _subject.CreateAsync(create, _userId));

        // Assert
        Assert.That(exception!.ParamName, Is.EqualTo("create.Name"));
    }

    [TestCase("", "Default")]
    [TestCase("   ", "Default")]
    [TestCase("NZBgeek", "NZBgeek")]
    [TestCase("  NZBgeek  ", "NZBgeek")]
    public async Task CreateAsync_CreatesEnabledConnectionWithSettings_WhenIndexerIsCreated(
        string indexerName,
        string expectedName)
    {
        // Arrange
        var create = new IndexerCreate
        {
            ProviderType = "provider-a",
            Name = indexerName,
            Settings = new Dictionary<string, string> { ["apiKey"] = "test-key" }
        };

        // Act
        var indexer = await _subject.CreateAsync(create, _userId).ConfigureAwait(false);

        // Assert
        _indexerRepository.Verify(
            repository => repository.CreateConnectionAsync(
                It.Is<IndexerConnection>(connection =>
                    connection.IndexerId == indexer.Id &&
                    connection.Name == expectedName &&
                    connection.Enabled &&
                    connection.Settings["apiKey"] == "test-key"),
                _userId,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [TestCase(IntegrationHealthStatus.Quarantined, true, IntegrationHealthStatus.Unknown, 0)]
    [TestCase(IntegrationHealthStatus.Quarantined, false, null, null)]
    [TestCase(IntegrationHealthStatus.Unhealthy, true, null, null)]
    public async Task PatchConnectionAsync_ResetsTheHealth_WhenAQuarantinedConnectionGetsNewSettings(
        IntegrationHealthStatus status,
        bool changesSettings,
        IntegrationHealthStatus? expectedStatus,
        int? expectedConsecutiveFailures)
    {
        // Arrange
        var connection = new IndexerConnection
        {
            Id = Guid.NewGuid(),
            IndexerId = Guid.NewGuid(),
            Name = "Tracker",
            Status = status,
            ConsecutiveFailures = 8,
        };
        _indexerConnectionRepository
            .Setup(repository => repository.GetByIdAsync(connection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(connection);
        var patch = new IndexerConnectionPatch
        {
            Name = new() { Value = "Renamed" },
            Settings = changesSettings ? new() { Update = new() { ["apiKey"] = "new-key" } } : null,
        };
        var saved = new IndexerConnectionPatch();
        _indexerRepository
            .Setup(repository => repository.PatchConnectionAsync(
                It.IsAny<IndexerConnectionPatch>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .Callback((IndexerConnectionPatch value, Guid? _, CancellationToken _) => saved = value)
            .ReturnsAsync(true);

        // Act
        await _subject.PatchConnectionAsync(connection.IndexerId, connection.Id, patch, _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(saved.Id, Is.EqualTo(connection.Id));
            Assert.That(saved.Settings, Is.EqualTo(patch.Settings));
            Assert.That(saved.Status?.Value, Is.EqualTo(expectedStatus));
            Assert.That(saved.ConsecutiveFailures?.Value, Is.EqualTo(expectedConsecutiveFailures));
            Assert.That(saved.LastError is null, Is.EqualTo(expectedStatus is null));
        }
    }

    [TestCase(
        ConfigurationFailureKind.None,
        IntegrationHealthStatus.Quarantined,
        3,
        IntegrationHealthStatus.Quarantined,
        4)]
    [TestCase(
        ConfigurationFailureKind.Transient,
        IntegrationHealthStatus.Quarantined,
        3,
        IntegrationHealthStatus.Quarantined,
        4)]
    [TestCase(
        ConfigurationFailureKind.Auth,
        IntegrationHealthStatus.Quarantined,
        3,
        IntegrationHealthStatus.Unhealthy,
        4)]
    [TestCase(
        ConfigurationFailureKind.Transient,
        IntegrationHealthStatus.Degraded,
        1,
        IntegrationHealthStatus.Degraded,
        2)]
    [TestCase(
        ConfigurationFailureKind.Transient,
        IntegrationHealthStatus.Degraded,
        2,
        IntegrationHealthStatus.Quarantined,
        3)]
    [TestCase(
        ConfigurationFailureKind.Transient,
        IntegrationHealthStatus.Unhealthy,
        1,
        IntegrationHealthStatus.Unhealthy,
        2)]
    public async Task TestConnectionAsync_RecordsTheStatus_WhenTheTestFails(
        ConfigurationFailureKind failureKind,
        IntegrationHealthStatus status,
        int consecutiveFailures,
        IntegrationHealthStatus expectedStatus,
        int expectedConsecutiveFailures)
    {
        // Arrange
        var indexer = new Indexer
        {
            Id = Guid.NewGuid(),
            Name = "Tracker",
            ProviderType = "tracker",
            DefinitionType = "cardigann",
            SchemaData = "{}",
        };
        var connection = new IndexerConnection
        {
            Id = Guid.NewGuid(),
            IndexerId = indexer.Id,
            Name = "Tracker",
            Status = status,
            ConsecutiveFailures = consecutiveFailures,
        };
        _indexerRepository
            .Setup(repository => repository.GetByIdAsync(indexer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(indexer);
        _indexerConnectionRepository
            .Setup(repository => repository.GetByIdAsync(connection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(connection);
        var integration = new Mock<IIndexerIntegration>();
        integration
            .Setup(value => value.TestConnectionAsync(
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConfigurationTestResult
            {
                Success = false,
                Message = "The indexer did not answer.",
                FailureKind = failureKind,
            });
        _runtimeIndexerFactory.Setup(factory => factory.Create(indexer)).Returns(integration.Object);

        // Act
        await _subject.TestConnectionAsync(indexer.Id, connection.Id).ConfigureAwait(false);

        // Assert
        _indexerRepository.Verify(
            repository => repository.PatchConnectionAsync(
                It.Is<IndexerConnectionPatch>(saved =>
                    saved.Status!.Value == expectedStatus &&
                    saved.ConsecutiveFailures!.Value == expectedConsecutiveFailures),
                null,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task TestConnectionAsync_EndsTheQuarantine_WhenTheTestSucceeds()
    {
        // Arrange
        var indexer = new Indexer { Id = Guid.NewGuid(), Name = "Tracker", ProviderType = "provider-a" };
        var connection = new IndexerConnection
        {
            Id = Guid.NewGuid(),
            IndexerId = indexer.Id,
            Name = "Tracker",
            Status = IntegrationHealthStatus.Quarantined,
            ConsecutiveFailures = 3,
        };
        _indexerRepository
            .Setup(repository => repository.GetByIdAsync(indexer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(indexer);
        _indexerConnectionRepository
            .Setup(repository => repository.GetByIdAsync(connection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(connection);

        // Act
        await _subject.TestConnectionAsync(indexer.Id, connection.Id).ConfigureAwait(false);

        // Assert
        _indexerRepository.Verify(
            repository => repository.PatchConnectionAsync(
                It.Is<IndexerConnectionPatch>(saved =>
                    saved.Status!.Value == IntegrationHealthStatus.Healthy && saved.ConsecutiveFailures!.Value == 0),
                null,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Test]
    public async Task ListCapabilitiesAsync_DoesNotCreateIntegration_WhenIndexerHasNoConnection()
    {
        // Arrange
        _indexerRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new Indexer
                {
                    Id = Guid.NewGuid(),
                    ProviderType = "cardigann",
                    Name = "Catalogue only",
                    DefinitionType = "cardigann",
                    SchemaData = "definition",
                },
            ]);

        // Act
        var capabilities = await _subject.ListCapabilitiesAsync().ConfigureAwait(false);

        // Assert
        Assert.That(capabilities, Is.Empty);
        _runtimeIndexerFactory.Verify(factory => factory.Create(It.IsAny<Indexer>()), Times.Never);
    }

    [Test]
    public void PatchAsync_ThrowsArgumentException_WhenProviderTypeIsUnknown()
    {
        // Arrange
        var indexerId = Guid.NewGuid();
        _indexerRepository
            .Setup(repository => repository.GetByIdAsync(indexerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Indexer
            {
                Id = indexerId,
                ProviderType = "provider-a",
                Name = "Indexer"
            });

        // Act
        var exception = Assert.ThrowsAsync<ArgumentException>(async () =>
            await _subject.PatchAsync(
                indexerId,
                new IndexerPatch { ProviderType = new() { Value = "missing" } },
                null).ConfigureAwait(false));

        // Assert
        Assert.That(
            exception!.Message,
            Is.EqualTo("No indexer integration is available for provider type missing."));
    }

    [Test]
    public void PatchAsync_ThrowsArgumentException_WhenNameIsBlank()
    {
        // Arrange
        var indexerId = Guid.NewGuid();
        _indexerRepository
            .Setup(repository => repository.GetByIdAsync(indexerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Indexer
            {
                Id = indexerId,
                ProviderType = "provider-a",
                Name = "Indexer"
            });

        // Act
        var exception = Assert.ThrowsAsync<ArgumentException>(async () =>
            await _subject.PatchAsync(
                indexerId,
                new IndexerPatch { Name = new() { Value = " " } },
                null).ConfigureAwait(false));

        // Assert
        Assert.That(exception!.Message, Is.EqualTo("Name is required."));
    }

    [Test]
    public async Task PatchAsync_UpdatesIndexer_WhenProviderTypeIsUnchangedAndIntegrationIsUnavailable()
    {
        // Arrange
        var indexerId = Guid.NewGuid();
        _indexerRepository
            .Setup(repository => repository.GetByIdAsync(indexerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Indexer
            {
                Id = indexerId,
                ProviderType = "torznab",
                Name = "Configured indexer"
            });

        // Act
        var result = await _subject.PatchAsync(
            indexerId,
            new IndexerPatch
            {
                ProviderType = new() { Value = "torznab" },
                Name = new() { Value = "Renamed indexer" }
            },
            _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            _indexerRepository.Verify(
                repository => repository.PatchAsync(
                    It.Is<IndexerPatch>(applied =>
                        applied.Id == indexerId &&
                        applied.ProviderType!.Value == "torznab" &&
                        applied.Name!.Value == "Renamed indexer"),
                    _userId,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [TestCase("", "Provider type is required.")]
    [TestCase(
        "nope",
        "No indexer integration is available for provider type nope.")]
    [TestCase(
        "cardigann",
        "No indexer integration is available for provider type cardigann.")]
    public void PatchAsync_ThrowsArgumentException_WhenRuntimeProviderTypeIsInvalid(
        string providerType,
        string expectedMessage)
    {
        // Arrange
        var indexerId = Guid.NewGuid();
        _indexerRepository
            .Setup(repository => repository.GetByIdAsync(indexerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Indexer
            {
                Id = indexerId,
                ProviderType = "runtime-provider",
                Name = "Runtime indexer",
                DefinitionType = "cardigann",
                SchemaData = "{}"
            });

        // Act
        var exception = Assert.ThrowsAsync<ArgumentException>(async () =>
            await _subject.PatchAsync(
                indexerId,
                new IndexerPatch { ProviderType = new() { Value = providerType } },
                null).ConfigureAwait(false));

        // Assert
        Assert.That(exception!.Message, Is.EqualTo(expectedMessage));
    }

    [Test]
    public async Task PatchAsync_UpdatesIndexer_WhenRuntimeProviderTypeMatchesDefinition()
    {
        // Arrange
        var indexerId = Guid.NewGuid();
        _indexerRepository
            .Setup(repository => repository.GetByIdAsync(indexerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Indexer
            {
                Id = indexerId,
                ProviderType = "stale-provider",
                Name = "Runtime indexer",
                DefinitionType = "cardigann",
                SchemaData = "{}"
            });

        // Act
        var result = await _subject.PatchAsync(
            indexerId,
            new IndexerPatch { ProviderType = new() { Value = "runtime-provider" } },
            _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            _indexerRepository.Verify(
                repository => repository.PatchAsync(
                    It.Is<IndexerPatch>(applied =>
                        applied.Id == indexerId &&
                        applied.ProviderType!.Value == "runtime-provider"),
                    _userId,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task DeleteFeedAsync_DeletesFeedDefinitionsAndConnections_WhenDependentsExist()
    {
        // Arrange
        var feedId = Guid.NewGuid();
        var indexerId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        var indexer = new Indexer
        {
            Id = indexerId,
            FeedId = feedId,
            ProviderType = "tracker-a",
            Name = "Tracker A"
        };
        var connection = new IndexerConnection
        {
            Id = connectionId,
            IndexerId = indexerId,
            Name = "Configured tracker"
        };
        _indexerRepository
            .Setup(repository => repository.QueryAsync(
                It.Is<IndexerQuery>(query => query.FeedId == feedId),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<Indexer> { Items = [indexer], TotalItems = 1 });
        _indexerConnectionRepository
            .Setup(repository => repository.QueryAsync(
                It.Is<IndexerConnectionQuery>(query => query.IndexerId == indexerId),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<IndexerConnection> { Items = [connection], TotalItems = 1 });

        // Act
        var result = await _feedSubject.DeleteFeedAsync(feedId, _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(indexerId, _userId, It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerFeedRepository.Verify(
                repository => repository.DeleteAsync(feedId, _userId, It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task DeleteFeedAsync_DeletesOnlyFeed_WhenNoDependentsExist()
    {
        // Arrange
        var feedId = Guid.NewGuid();

        // Act
        var result = await _feedSubject.DeleteFeedAsync(feedId, _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.True);
            _indexerRepository.Verify(
                repository => repository.DeleteConnectionAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerFeedRepository.Verify(
                repository => repository.DeleteAsync(feedId, _userId, It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task PatchFeedAsync_ForwardsTheSettingsPatch_WhenThePatchNamesOneKey()
    {
        // Arrange
        var feedId = Guid.NewGuid();
        IndexerFeedPatch? applied = null;
        _indexerFeedRepository
            .Setup(repository => repository.PatchAsync(
                It.IsAny<IndexerFeedPatch>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .Callback((IndexerFeedPatch feedPatch, Guid? _, CancellationToken _) => applied = feedPatch)
            .ReturnsAsync(true);
        var patch = new IndexerFeedPatch
        {
            Settings = new()
            {
                Add = new Dictionary<string, string>
                {
                    ["url"] = "https://feeds.example/other"
                }
            }
        };

        // Act
        var patched = await _feedSubject.PatchFeedAsync(feedId, patch, _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(patched, Is.True);
            Assert.That(applied!.Id, Is.EqualTo(feedId));
            Assert.That(applied.Settings!.Add!["url"], Is.EqualTo("https://feeds.example/other"));
            Assert.That(applied.Settings.Remove, Is.Null);
        }
    }

    [Test]
    public async Task SyncFeedIndexersAsync_CreatesAttachedIndexer_WhenFeedIsFresh()
    {
        // Arrange
        var feed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ExtensionId = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Cardigann"
        };
        var incoming = new Indexer
        {
            ProviderType = "tracker-a",
            Name = "Tracker A"
        };

        // Act
        await _feedSubject.SyncFeedIndexersAsync(feed, [incoming], _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(incoming.Id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(incoming.FeedId, Is.EqualTo(feed.Id));
            Assert.That(incoming.ExtensionId, Is.EqualTo(feed.ExtensionId));
            _indexerRepository.Verify(
                repository => repository.CreateAsync(incoming, _userId, It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.UpdateAsync(
                    It.IsAny<Indexer>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task SyncFeedIndexersAsync_ReattachesOrphanAndPreservesConnection_WhenProviderIdentityMatches()
    {
        // Arrange
        var feed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Recreated Cardigann"
        };
        var orphanId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        var orphan = new Indexer
        {
            Id = orphanId,
            FeedId = null,
            ProviderType = "tracker-a",
            Name = "Old Tracker A",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 1, 1)
        };
        var connection = new IndexerConnection
        {
            Id = connectionId,
            IndexerId = orphanId,
            Name = "Configured tracker"
        };
        var incoming = new Indexer
        {
            ProviderType = "TRACKER-A",
            Name = "Updated Tracker A",
            Description = "Updated definition"
        };
        _indexerRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([orphan]);
        _indexerConnectionRepository
            .Setup(repository => repository.QueryAsync(
                It.Is<IndexerConnectionQuery>(query => query.IndexerId == orphanId),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<IndexerConnection> { Items = [connection], TotalItems = 1 });

        // Act
        await _feedSubject.SyncFeedIndexersAsync(feed, [incoming], _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(orphan.Id, Is.EqualTo(orphanId));
            Assert.That(orphan.FeedId, Is.EqualTo(feed.Id));
            Assert.That(orphan.ProviderType, Is.EqualTo("TRACKER-A"));
            Assert.That(orphan.Name, Is.EqualTo("Updated Tracker A"));
            Assert.That(orphan.Description, Is.EqualTo("Updated definition"));
            _indexerRepository.Verify(
                repository => repository.UpdateAsync(
                    It.Is<Indexer>(indexer => indexer.Id == orphanId && indexer.FeedId == feed.Id),
                    _userId,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.CreateAsync(
                    It.IsAny<Indexer>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(orphanId, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.DeleteConnectionAsync(
                    connectionId,
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task SyncFeedIndexersAsync_ReattachesOrphanAndDeletesAttachedDuplicate_WhenBothMatch()
    {
        // Arrange
        var feed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Recreated Cardigann"
        };
        var orphanId = Guid.NewGuid();
        var duplicateId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        var orphan = new Indexer
        {
            Id = orphanId,
            ProviderType = "tracker-a",
            Name = "Original Tracker A",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 1, 1)
        };
        var duplicate = new Indexer
        {
            Id = duplicateId,
            FeedId = feed.Id,
            ProviderType = "tracker-a",
            Name = "Duplicate Tracker A",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 2, 1)
        };
        var connection = new IndexerConnection
        {
            Id = connectionId,
            IndexerId = orphanId,
            Name = "Configured tracker"
        };
        var incoming = new Indexer
        {
            ProviderType = "tracker-a",
            Name = "Updated Tracker A"
        };
        _indexerRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([duplicate, orphan]);
        _indexerConnectionRepository
            .Setup(repository => repository.QueryAsync(
                It.Is<IndexerConnectionQuery>(query => query.IndexerId == orphanId),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<IndexerConnection> { Items = [connection], TotalItems = 1 });

        // Act
        await _feedSubject.SyncFeedIndexersAsync(feed, [incoming], _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(orphan.FeedId, Is.EqualTo(feed.Id));
            _indexerRepository.Verify(
                repository => repository.UpdateAsync(
                    It.Is<Indexer>(indexer => indexer.Id == orphanId && indexer.FeedId == feed.Id),
                    _userId,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(duplicateId, _userId, It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(orphanId, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.DeleteConnectionAsync(
                    connectionId,
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.CreateAsync(
                    It.IsAny<Indexer>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task SyncFeedIndexersAsync_KeepsOrphanAndAttachedIndexer_WhenAnotherFeedExists()
    {
        // Arrange
        var feed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Cardigann A"
        };
        var otherFeed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Cardigann B"
        };
        var attachedId = Guid.NewGuid();
        var orphanId = Guid.NewGuid();
        var attachedConnectionId = Guid.NewGuid();
        var orphanConnectionId = Guid.NewGuid();
        var attached = new Indexer
        {
            Id = attachedId,
            FeedId = feed.Id,
            ProviderType = "tracker-a",
            Name = "Tracker A",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 2, 1)
        };
        var orphan = new Indexer
        {
            Id = orphanId,
            FeedId = null,
            ProviderType = "tracker-a",
            Name = "Tracker A from the other feed",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 1, 1)
        };
        var attachedConnection = new IndexerConnection
        {
            Id = attachedConnectionId,
            IndexerId = attachedId,
            Name = "Configured tracker"
        };
        var orphanConnection = new IndexerConnection
        {
            Id = orphanConnectionId,
            IndexerId = orphanId,
            Name = "Configured tracker from the other feed"
        };
        var incoming = new Indexer
        {
            ProviderType = "tracker-a",
            Name = "Updated Tracker A"
        };
        _indexerFeedRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([feed, otherFeed]);
        _indexerRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([attached, orphan]);
        _indexerConnectionRepository
            .Setup(repository => repository.QueryAsync(
                It.Is<IndexerConnectionQuery>(query => query.IndexerId == attachedId),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<IndexerConnection> { Items = [attachedConnection], TotalItems = 1 });
        _indexerConnectionRepository
            .Setup(repository => repository.QueryAsync(
                It.Is<IndexerConnectionQuery>(query => query.IndexerId == orphanId),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<IndexerConnection> { Items = [orphanConnection], TotalItems = 1 });

        // Act
        await _feedSubject.SyncFeedIndexersAsync(feed, [incoming], _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(orphan.FeedId, Is.Null);
            Assert.That(orphan.Name, Is.EqualTo("Tracker A from the other feed"));
            Assert.That(attached.Name, Is.EqualTo("Updated Tracker A"));
            _indexerRepository.Verify(
                repository => repository.UpdateAsync(
                    It.Is<Indexer>(indexer => indexer.Id == attachedId),
                    _userId,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.UpdateAsync(
                    It.Is<Indexer>(indexer => indexer.Id == orphanId),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.DeleteConnectionAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task SyncFeedIndexersAsync_KeepsRemainingOrphans_WhenSeveralShareOneProviderType()
    {
        // Arrange
        var feed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Recreated Cardigann"
        };
        var oldestId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var thirdId = Guid.NewGuid();
        var oldest = new Indexer
        {
            Id = oldestId,
            FeedId = null,
            ProviderType = "tracker-a",
            Name = "Tracker A",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 1, 1)
        };
        var second = new Indexer
        {
            Id = secondId,
            FeedId = null,
            ProviderType = "tracker-a",
            Name = "Tracker A",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 2, 1)
        };
        var third = new Indexer
        {
            Id = thirdId,
            FeedId = null,
            ProviderType = "tracker-a",
            Name = "Tracker A",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 3, 1)
        };
        var incoming = new Indexer
        {
            ProviderType = "tracker-a",
            Name = "Updated Tracker A"
        };
        _indexerRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([third, oldest, second]);

        // Act
        await _feedSubject.SyncFeedIndexersAsync(feed, [incoming], _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(oldest.FeedId, Is.EqualTo(feed.Id));
            _indexerRepository.Verify(
                repository => repository.UpdateAsync(
                    It.Is<Indexer>(indexer => indexer.Id == oldestId),
                    _userId,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task SyncFeedIndexersAsync_DeletesNothing_WhenTheSyncDiscoveredNoIndexers()
    {
        // Arrange
        var feed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Cardigann"
        };
        var attached = new Indexer
        {
            Id = Guid.NewGuid(),
            FeedId = feed.Id,
            ProviderType = "tracker-a",
            Name = "Tracker A",
            DefinitionType = "cardigann",
            CreatedAt = new DateTime(2026, 1, 1)
        };
        _indexerRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([attached]);

        // Act
        await _feedSubject.SyncFeedIndexersAsync(feed, [], _userId).ConfigureAwait(false);

        // Assert
        _indexerRepository.Verify(
            repository => repository.DeleteAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Test]
    public async Task SyncFeedIndexersAsync_KeepsIndexer_WhenItCarriesNoFeedDefinition()
    {
        // Arrange
        var feed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Cardigann"
        };
        var manualId = Guid.NewGuid();
        var connectionId = Guid.NewGuid();
        var manual = new Indexer
        {
            Id = manualId,
            FeedId = null,
            ProviderType = "tracker-a",
            Name = "Hand configured Tracker A",
            CreatedAt = new DateTime(2026, 1, 1)
        };
        var connection = new IndexerConnection
        {
            Id = connectionId,
            IndexerId = manualId,
            Name = "Configured tracker"
        };
        var incoming = new Indexer
        {
            ProviderType = "tracker-a",
            Name = "Feed Tracker A"
        };
        _indexerRepository
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([manual]);
        _indexerConnectionRepository
            .Setup(repository => repository.QueryAsync(
                It.Is<IndexerConnectionQuery>(query => query.IndexerId == manualId),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<IndexerConnection> { Items = [connection], TotalItems = 1 });

        // Act
        await _feedSubject.SyncFeedIndexersAsync(feed, [incoming], _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manual.FeedId, Is.Null);
            Assert.That(manual.Name, Is.EqualTo("Hand configured Tracker A"));
            _indexerRepository.Verify(
                repository => repository.CreateAsync(incoming, _userId, It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.UpdateAsync(
                    It.IsAny<Indexer>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
            _indexerRepository.Verify(
                repository => repository.DeleteConnectionAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task SyncFeedIndexersAsync_UpdatesSingleIndexer_WhenRunTwice()
    {
        // Arrange
        var feed = new IndexerFeed
        {
            Id = Guid.NewGuid(),
            ProviderType = "cardigann",
            Name = "Cardigann"
        };
        var first = new Indexer
        {
            ProviderType = "tracker-a",
            Name = "Tracker A"
        };
        var second = new Indexer
        {
            ProviderType = "tracker-a",
            Name = "Updated Tracker A"
        };
        _indexerRepository
            .SetupSequence(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([first]);

        // Act
        await _feedSubject.SyncFeedIndexersAsync(feed, [first], _userId).ConfigureAwait(false);
        await _feedSubject.SyncFeedIndexersAsync(feed, [second], _userId).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(first.FeedId, Is.EqualTo(feed.Id));
            Assert.That(first.Name, Is.EqualTo("Updated Tracker A"));
            _indexerRepository.Verify(
                repository => repository.CreateAsync(
                    It.IsAny<Indexer>(),
                    _userId,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.UpdateAsync(
                    It.Is<Indexer>(indexer => indexer.Id == first.Id),
                    _userId,
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _indexerRepository.Verify(
                repository => repository.DeleteAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [TestFixture]
    public sealed class IndexerServiceSearchTests
    {
        private static readonly Guid IndexerAId = new("11111111-1111-1111-1111-111111111111");
        private static readonly Guid IndexerBId = new("22222222-2222-2222-2222-222222222222");
        private static readonly Guid ConnectionAId = new("33333333-3333-3333-3333-333333333333");
        private static readonly Guid ConnectionBId = new("44444444-4444-4444-4444-444444444444");
        private static readonly Guid DisabledConnectionId = new("55555555-5555-5555-5555-555555555555");
        private static readonly Guid ContentHierarchyItemId = new("66666666-6666-6666-6666-666666666666");
        private static readonly Guid StoredReleaseId = new("77777777-7777-7777-7777-777777777777");

        private Mock<IIndexerRepository> _indexers = null!;
        private Mock<IIndexerConnectionRepository> _indexerConnections = null!;
        private Mock<IContentHierarchyItemRepository> _contentHierarchyItems = null!;
        private Mock<IReleaseRepository> _releases = null!;
        private Mock<IReleaseScopeRepository> _releaseScopes = null!;
        private Mock<IIndexerIntegration> _integrationA = null!;
        private Mock<IIndexerIntegration> _integrationB = null!;
        private IIndexerService _subject = null!;

        [SetUp]
        public void SetUp()
        {
            _indexers = new Mock<IIndexerRepository> { CallBase = true };
            _indexers
                .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new Indexer
                    {
                        Id = IndexerAId,
                        ProviderType = "indexer-a",
                        Name = "Indexer A",
                        CreatedAt = DateTime.UtcNow,
                    },
                    new Indexer
                    {
                        Id = IndexerBId,
                        ProviderType = "indexer-b",
                        Name = "Indexer B",
                        CreatedAt = DateTime.UtcNow,
                    },
                ]);

            _indexerConnections = new Mock<IIndexerConnectionRepository> { CallBase = true };
            _indexerConnections
                .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new IndexerConnection
                    {
                        Id = ConnectionAId,
                        IndexerId = IndexerAId,
                        Name = "Connection A",
                        Enabled = true,
                        CreatedAt = DateTime.UtcNow,
                    },
                    new IndexerConnection
                    {
                        Id = ConnectionBId,
                        IndexerId = IndexerBId,
                        Name = "Connection B",
                        Enabled = true,
                        CreatedAt = DateTime.UtcNow,
                    },
                    new IndexerConnection
                    {
                        Id = DisabledConnectionId,
                        IndexerId = IndexerBId,
                        Name = "Connection C",
                        Enabled = false,
                        CreatedAt = DateTime.UtcNow,
                    },
                ]);

            _contentHierarchyItems = new Mock<IContentHierarchyItemRepository> { CallBase = true };
            _contentHierarchyItems
                .Setup(repository => repository.GetByIdAsync(ContentHierarchyItemId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ContentHierarchyItem
                {
                    Id = ContentHierarchyItemId,
                    ContentType = "movie",
                    Level = "movie",
                    Slug = "the-salt-roads",
                    Name = "The Salt Roads",
                });

            _releases = new Mock<IReleaseRepository> { CallBase = true };
            _releases
                .Setup(repository => repository.UpdateAsync(
                    It.IsAny<Release>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
            _releases
                .Setup(repository => repository.CreateAsync(
                    It.IsAny<Release>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((Release release, Guid? _, CancellationToken _) => release);

            _releaseScopes = new Mock<IReleaseScopeRepository> { CallBase = true };
            _releaseScopes
                .Setup(repository => repository.QueryAsync(
                    It.IsAny<ReleaseScopeQuery>(),
                    It.IsAny<PagingParameter>(),
                    It.IsAny<SortParameter?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PagedList<ReleaseScope>());

            _integrationA = new Mock<IIndexerIntegration>();
            _integrationA.SetupGet(integration => integration.ProviderType).Returns("indexer-a");
            _integrationA.SetupGet(integration => integration.SupportedContentTypes).Returns([]);
            _integrationA
                .SetupGet(integration => integration.SearchFacets)
                .Returns([new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "q", "imdbid" }]);
            _integrationA.SetupGet(integration => integration.SupportsKeywordSearch).Returns(true);
            _integrationA
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            _integrationB = new Mock<IIndexerIntegration>();
            _integrationB.SetupGet(integration => integration.ProviderType).Returns("indexer-b");
            _integrationB.SetupGet(integration => integration.SupportedContentTypes).Returns([]);
            _integrationB
                .SetupGet(integration => integration.SearchFacets)
                .Returns([new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "q", "imdbid" }]);
            _integrationB.SetupGet(integration => integration.SupportsKeywordSearch).Returns(true);
            _integrationB
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);

            var transactions = new Mock<ITransactionManager>();
            transactions
                .Setup(manager => manager.ExecuteWithTransactionAsync(
                    It.IsAny<Func<CancellationToken, Task>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((Func<CancellationToken, Task> operation, CancellationToken token) => operation(token));
            transactions
                .Setup(manager => manager.ExecuteWithTransactionAsync(
                    It.IsAny<Func<CancellationToken, Task<Guid?>>>(),
                    It.IsAny<CancellationToken>()))
                .Returns((Func<CancellationToken, Task<Guid?>> operation, CancellationToken token) => operation(token));

            var executor = new ReleaseSearchQueryExecutor(
                _indexers.Object,
                _indexerConnections.Object,
                Mock.Of<IEventBus>(),
                [_integrationA.Object, _integrationB.Object],
                [],
                TimeProvider.System,
                NullLogger<ReleaseSearchQueryExecutor>.Instance,
            releaseEvaluationService: Mock.Of<IReleaseEvaluationService>(),
            cacheFactory: new MemoryCacheFactory(new MemoryCacheStore(TimeProvider.System)),
            releaseComparers: [],
            searchOptions: new SearchOptions());

            _subject = new IndexerService(
                _indexers.Object,
                _indexerConnections.Object,
                Mock.Of<IIndexerFeedRepository>(),
                _contentHierarchyItems.Object,
                _releases.Object,
                _releaseScopes.Object,
                [_integrationA.Object, _integrationB.Object],
                [],
                [],
                Mock.Of<ISettingsService>(),
                transactions.Object,
                Mock.Of<IEventBus>(),
                executor,
                TimeProvider.System,
                NullLogger<IndexerService>.Instance);
        }

        [Test]
        public async Task ListCapabilitiesAsync_ReturnsAdvertisedFacets_WhenIntegrationIsRegistered()
        {
            // Act
            var capabilities = await _subject.ListCapabilitiesAsync().ConfigureAwait(false);

            // Assert
            var indexerA = capabilities.Single(capability => capability.IndexerId == IndexerAId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(capabilities, Has.Count.EqualTo(2));
                Assert.That(indexerA.SupportsKeywordSearch, Is.True);
                Assert.That(indexerA.SearchFacets, Has.Count.EqualTo(1));
                Assert.That(indexerA.SearchFacets[0], Is.EquivalentTo(["q", "imdbid"]));
            }
        }

        [Test]
        public async Task ListCapabilitiesAsync_ReturnsEmptyCapabilities_WhenOneDefinitionIsInvalid()
        {
            // Arrange
            _integrationA.SetupGet(integration => integration.SearchFacets).Throws(new InvalidOperationException());

            // Act
            var capabilities = await _subject.ListCapabilitiesAsync().ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(capabilities, Has.Count.EqualTo(2));
                Assert.That(
                    capabilities.Single(capability => capability.IndexerId == IndexerAId).SearchFacets,
                    Is.Empty);
                Assert.That(
                    capabilities.Single(capability => capability.IndexerId == IndexerBId).SearchFacets,
                    Is.Not.Empty);
            }
        }

        [Test]
        public async Task SearchAsync_ReturnsNoCandidates_WhenSelectedIndexersDoNotSupportTheQuery()
        {
            // Arrange
            _integrationA.SetupGet(integration => integration.SupportsKeywordSearch).Returns(false);
            _integrationB.SetupGet(integration => integration.SupportsKeywordSearch).Returns(false);
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId, ConnectionBId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response!.Candidates, Is.Empty);
                Assert.That(response.ConnectionsAttempted, Is.EqualTo(0));
                Assert.That(response.ConnectionsSkipped, Is.EqualTo(2));
            }
        }

        [Test]
        public async Task SearchAsync_KeepsResponse_WhenOneIndexerDoesNotSupportTheQuery()
        {
            // Arrange
            _integrationA.SetupGet(integration => integration.SupportsKeywordSearch).Returns(false);
            _integrationB
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Release { Protocol = "torrent", Title = "Release B", ExternalId = "b1" }]);
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId, ConnectionBId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.Not.Null);
                Assert.That(response!.Candidates[0].Release.Title, Is.EqualTo("Release B"));
                Assert.That(response.ConnectionsAttempted, Is.EqualTo(1));
                Assert.That(response.ConnectionsSkipped, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task SearchAsync_KeepsResponse_WhenSelectionIncludesDisabledAndUnsupportedConnections()
        {
            // Arrange
            _integrationA.SetupGet(integration => integration.SupportsKeywordSearch).Returns(false);
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId, DisabledConnectionId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.Not.Null);
                Assert.That(response!.ConnectionsAttempted, Is.EqualTo(0));
                Assert.That(response.ConnectionsSkipped, Is.EqualTo(2));
            }
        }

        [Test]
        public async Task SearchAsync_KeepsSuccessfulResults_WhenOneDefinitionIsInvalid()
        {
            // Arrange
            _integrationA
                .SetupGet(integration => integration.SearchFacets)
                .Throws(new InvalidOperationException("Invalid definition."));
            _integrationB
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Release { Protocol = "torrent", Title = "Release B", ExternalId = "b1" }]);
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId, ConnectionBId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            var failed = response!.Connections.Single(connection => connection.ConnectionId == ConnectionAId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.Candidates[0].Release.Title, Is.EqualTo("Release B"));
                Assert.That(response.ConnectionsAttempted, Is.EqualTo(1));
                Assert.That(response.ConnectionsSkipped, Is.EqualTo(0));
                Assert.That(failed.Warning, Is.EqualTo("provider-error:InvalidOperationException"));
            }
        }

        [Test]
        public async Task SearchAsync_ReturnsNoCandidates_WhenTheQueryIsEmpty()
        {
            // Arrange
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId],
                Query = new ReleaseSearchRequest(),
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response!.Candidates, Is.Empty);
                Assert.That(response.ConnectionsAttempted, Is.EqualTo(0));
                Assert.That(response.ConnectionsSkipped, Is.EqualTo(1));
            }
        }

        [Test]
        public async Task SearchAsync_QueriesOnlyTheSelectedConnection_WhenOneConnectionIsSelected()
        {
            // Arrange
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response!.Connections, Has.Count.EqualTo(1));
                Assert.That(response.ConnectionsAttempted, Is.EqualTo(1));
                Assert.That(response.ConnectionsSkipped, Is.EqualTo(0));
            }

            _integrationB.Verify(
                integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Test]
        public async Task SearchAsync_UsesInteractiveAdmission_WhenTheRequestComesFromIndexerSearch()
        {
            // Arrange
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId],
                Query = new ReleaseSearchRequest { Title = "the salt roads", IsInteractive = false }
            };

            // Act
            await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            _integrationA.Verify(integration => integration.SearchAsync(
                It.Is<ReleaseSearchRequest>(query => query.IsInteractive),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Test]
        public async Task SearchAsync_SkipsTheDisabledConnection_WhenTheSelectionIncludesIt()
        {
            // Arrange
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId, DisabledConnectionId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            var disabled = response!.Connections.Single(connection => connection.ConnectionId == DisabledConnectionId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.Connections, Has.Count.EqualTo(2));
                Assert.That(response.ConnectionsAttempted, Is.EqualTo(1));
                Assert.That(response.ConnectionsSkipped, Is.EqualTo(1));
                Assert.That(disabled.Enabled, Is.False);
                Assert.That(disabled.Attempted, Is.False);
                Assert.That(disabled.SkippedReason, Is.EqualTo("disabled"));
            }
        }

        [Test]
        public async Task SearchAsync_ReturnsNoCandidates_WhenEverySelectedConnectionIsDisabled()
        {
            // Arrange
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [DisabledConnectionId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.Not.Null);
                Assert.That(response!.Candidates, Is.Empty);
                Assert.That(response.ConnectionsAttempted, Is.EqualTo(0));
                Assert.That(response.ConnectionsSkipped, Is.EqualTo(1));
            }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        [TestCase(false, true)]
        public async Task SearchAsync_UsesProviderOutcomes_WhenNoProviderReturnsMatches(
            bool includeHealthy,
            bool includeFailing)
        {
            // Arrange
            _integrationA
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([]);
            _integrationB
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new TaskCanceledException("The request timed out.", new TimeoutException()));
            var request = new IndexerSearchRequest
            {
                ConnectionIds =
                [
                    .. includeHealthy ? new[] { ConnectionAId } : [],
                    .. includeFailing ? new[] { ConnectionBId } : [],
                ],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act and Assert
            if (includeFailing && !includeHealthy)
            {
                Assert.ThrowsAsync<InvalidOperationException>(() => _subject.SearchAsync(request));
                return;
            }

            var response = await _subject.SearchAsync(request).ConfigureAwait(false);
            Assert.That(response!.Candidates, Is.Empty);
        }

        [Test]
        public async Task SearchAsync_KeepsTheSuccessfulResults_WhenOneConnectionFails()
        {
            // Arrange
            _integrationA
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Release { Protocol = "torrent", Title = "Release A", ExternalId = "a1" }]);
            _integrationB
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("The indexer refused the query."));
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId, ConnectionBId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            var failed = response!.Connections.Single(connection => connection.ConnectionId == ConnectionBId);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response.Candidates, Has.Count.EqualTo(1));
                Assert.That(response.Candidates[0].Release.Title, Is.EqualTo("Release A"));
                Assert.That(failed.Warning, Is.EqualTo("provider-error:InvalidOperationException"));
            }
        }

        [Test]
        public async Task SearchAsync_CoalescesTheRelease_WhenTwoConnectionsReportTheSameIdentityKey()
        {
            // Arrange
            _integrationA
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new Release
                    {
                        Protocol = "torrent",
                        Title = "The.Salt.Roads.2019.1080p",
                        ExternalId = "a1",
                        IdentityKeys = { new ReleaseIdentityKey { Authority = "infohash", Value = "abc" } },
                    },
                ]);
            _integrationB
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new Release
                    {
                        Protocol = "torrent",
                        Title = "The.Salt.Roads.2019.1080p",
                        ExternalId = "b1",
                        IdentityKeys = { new ReleaseIdentityKey { Authority = "infohash", Value = "abc" } },
                    },
                ]);
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId, ConnectionBId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response!.Candidates, Has.Count.EqualTo(1));
                Assert.That(
                    response.Candidates[0].ConnectionIds,
                    Is.EquivalentTo([ConnectionAId, ConnectionBId]));
                Assert.That(response.Candidates[0].Key, Is.EqualTo("[\"identity\",\"infohash\",\"abc\"]"));
            }
        }

        [Test]
        public async Task SearchAsync_ReturnsTheStoredReleaseId_WhenACandidateIsAlreadyStored()
        {
            // Arrange
            _integrationA
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Release { Protocol = "torrent", Title = "The.Salt.Roads.2019.1080p" }]);
            _releases
                .Setup(repository => repository.UpdateAsync(
                    It.IsAny<Release>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((Release release, Guid? _, CancellationToken _) =>
                {
                    release.Id = StoredReleaseId;
                    return true;
                });
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            Assert.That(response!.Candidates.Select(candidate => candidate.Release.Id), Is.EqualTo([StoredReleaseId]));
        }

        [Test]
        public async Task SearchAsync_MarksTheStoredReleaseObserved_WhenACandidateIsAlreadyStored()
        {
            // Arrange
            _integrationA
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync([new Release { Protocol = "torrent", Title = "The.Salt.Roads.2019.1080p" }]);
            _releases
                .Setup(repository => repository.UpdateAsync(
                    It.IsAny<Release>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync((Release release, Guid? _, CancellationToken _) =>
                {
                    release.Id = StoredReleaseId;
                    return true;
                });
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            _releases.Verify(
                repository => repository.MarkObservedAsync(
                    It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { StoredReleaseId })),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Test]
        public async Task SearchAsync_ReturnsDistinctKeys_WhenUsenetIndexersReportTheSamePost()
        {
            // Arrange
            var publishDate = new DateTime(2026, 8, 1, 0, 0, 0, DateTimeKind.Utc);
            _integrationA
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new Release
                    {
                        Protocol = "usenet",
                        Title = "Same post",
                        ExternalId = "same-post",
                        PublishDate = publishDate,
                        Size = 1_000,
                    },
                ]);
            _integrationB
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new Release
                    {
                        Protocol = "usenet",
                        Title = "Same post",
                        ExternalId = "same-post",
                        PublishDate = publishDate,
                        Size = 1_000,
                    },
                ]);
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId, ConnectionBId],
                Query = new ReleaseSearchRequest { Title = "same post" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response!.Candidates, Has.Count.EqualTo(2));
                Assert.That(response.Candidates.Select(candidate => candidate.Key), Is.EquivalentTo(
                [
                    "[\"source\",\"11111111-1111-1111-1111-111111111111\",\"same-post\"]",
                    "[\"source\",\"22222222-2222-2222-2222-222222222222\",\"same-post\"]",
                ]));
            }
        }

        [Test]
        public async Task SearchAsync_OrdersCandidates_WhenPublishDatesDiffer()
        {
            // Arrange
            _integrationA
                .Setup(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new Release
                    {
                        Protocol = "torrent",
                        Title = "Older",
                        ExternalId = "a1",
                        PublishDate = new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    },
                    new Release
                    {
                        Protocol = "torrent",
                        Title = "Newer",
                        ExternalId = "a2",
                        PublishDate = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    },
                ]);
            var request = new IndexerSearchRequest
            {
                ConnectionIds = [ConnectionAId],
                Query = new ReleaseSearchRequest { Title = "the salt roads" },
            };

            // Act
            var response = await _subject.SearchAsync(request).ConfigureAwait(false);

            // Assert
            Assert.That(response!.Candidates.Select(candidate => candidate.Release.Title), Is.EqualTo(
            [
                "Newer",
                "Older",
            ]));
        }

        [Test]
        public async Task MatchAsync_ReturnsNull_WhenTheContentItemDoesNotExist()
        {
            // Arrange
            _releases
                .Setup(repository => repository.GetByIdAsync(StoredReleaseId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Release
                {
                    Id = StoredReleaseId,
                    Protocol = "torrent",
                    Title = "The.Salt.Roads.2019.1080p",
                });

            // Act
            var releaseId = await _subject.MatchAsync(Guid.NewGuid(), StoredReleaseId, null).ConfigureAwait(false);

            // Assert
            Assert.That(releaseId, Is.Null);
        }

        [Test]
        public async Task MatchAsync_ReturnsNull_WhenTheReleaseIsNotStored()
        {
            // Act
            var releaseId = await _subject.MatchAsync(ContentHierarchyItemId, StoredReleaseId, null)
                .ConfigureAwait(false);

            // Assert
            Assert.That(releaseId, Is.Null);
        }

        [Test]
        public async Task MatchAsync_AddsTheScopeRowAndWritesNoRelease_WhenTheReleaseIsStored()
        {
            // Arrange
            _releases
                .Setup(repository => repository.GetByIdAsync(StoredReleaseId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Release
                {
                    Id = StoredReleaseId,
                    Protocol = "torrent",
                    Title = "The.Salt.Roads.2019.1080p",
                });

            // Act
            var releaseId = await _subject.MatchAsync(ContentHierarchyItemId, StoredReleaseId, null)
                .ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(releaseId, Is.EqualTo(StoredReleaseId));
                _releaseScopes.Verify(
                    repository => repository.CreateAsync(
                        It.Is<ReleaseScope>(scope =>
                            scope.ReleaseId == StoredReleaseId &&
                            scope.ContentHierarchyItemId == ContentHierarchyItemId),
                        null,
                        It.IsAny<CancellationToken>()),
                    Times.Once);
                _releases.Verify(
                    repository => repository.UpdateAsync(
                        It.IsAny<Release>(),
                        It.IsAny<Guid?>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
                _releases.Verify(
                    repository => repository.CreateAsync(
                        It.IsAny<Release>(),
                        It.IsAny<Guid?>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
            }
        }

        [Test]
        public async Task MatchAsync_ClearsTheUnmatch_WhenTheScopeRowIsUnmatched()
        {
            // Arrange
            var scopeId = Guid.NewGuid();
            _releases
                .Setup(repository => repository.GetByIdAsync(StoredReleaseId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Release
                {
                    Id = StoredReleaseId,
                    Protocol = "torrent",
                    Title = "The.Salt.Roads.2019.1080p",
                });
            _releaseScopes
                .Setup(repository => repository.QueryAsync(
                    It.IsAny<ReleaseScopeQuery>(),
                    It.IsAny<PagingParameter>(),
                    It.IsAny<SortParameter?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PagedList<ReleaseScope>
                {
                    Items =
                    [
                        new ReleaseScope
                        {
                            Id = scopeId,
                            ContentHierarchyItemId = ContentHierarchyItemId,
                            Status = ReleaseScopeStatus.Unmatched,
                        },
                    ],
                });

            // Act
            await _subject.MatchAsync(ContentHierarchyItemId, StoredReleaseId, null).ConfigureAwait(false);

            // Assert
            _releaseScopes.Verify(
                repository => repository.UpdateAsync(
                    It.Is<ReleaseScope>(scope => scope.Id == scopeId && scope.Status == ReleaseScopeStatus.Matched),
                    null,
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }

        [Test]
        public async Task FetchPayloadAsync_FetchesThePayloadWithTheConnectionSettings_WhenTheConnectionExists()
        {
            // Arrange
            using var payload = new HttpResponseMessage(HttpStatusCode.OK);
            _indexerConnections
                .Setup(repository => repository.GetByIdAsync(ConnectionAId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new IndexerConnection
                {
                    Id = ConnectionAId,
                    IndexerId = IndexerAId,
                    Name = "Connection A",
                    Enabled = true,
                    Settings = new Dictionary<string, string> { ["username"] = "account-a" },
                });
            _indexers
                .Setup(repository => repository.GetByIdAsync(IndexerAId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Indexer { Id = IndexerAId, ProviderType = "indexer-a", Name = "Indexer A" });
            _integrationA
                .Setup(integration => integration.FetchPayloadAsync(
                    new Uri("https://tracker.test/download.php?id=7"),
                    It.Is<IReadOnlyDictionary<string, string>>(settings => settings["username"] == "account-a"),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(payload);

            // Act
            var response = await _subject
                .FetchPayloadAsync(ConnectionAId, new Uri("https://tracker.test/download.php?id=7"))
                .ConfigureAwait(false);

            // Assert
            Assert.That(response, Is.SameAs(payload));
        }

        [Test]
        public async Task FetchPayloadAsync_ReturnsNull_WhenTheConnectionNoLongerExists()
        {
            // Act
            var response = await _subject
                .FetchPayloadAsync(ConnectionAId, new Uri("https://tracker.test/download.php?id=7"))
                .ConfigureAwait(false);

            // Assert
            Assert.That(response, Is.Null);
        }

        [Test]
        public async Task FetchPayloadAsync_ReturnsNull_WhenTheConnectionIsDisabled()
        {
            // Arrange
            _indexerConnections
                .Setup(repository => repository.GetByIdAsync(DisabledConnectionId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new IndexerConnection
                {
                    Id = DisabledConnectionId,
                    IndexerId = IndexerAId,
                    Name = "Connection C",
                    Enabled = false,
                });
            _indexers
                .Setup(repository => repository.GetByIdAsync(IndexerAId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Indexer { Id = IndexerAId, ProviderType = "indexer-a", Name = "Indexer A" });

            // Act
            var response = await _subject
                .FetchPayloadAsync(DisabledConnectionId, new Uri("https://tracker.test/download.php?id=7"))
                .ConfigureAwait(false);

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response, Is.Null);
                _integrationA.Verify(
                    integration => integration.FetchPayloadAsync(
                        It.IsAny<Uri>(),
                        It.IsAny<IReadOnlyDictionary<string, string>>(),
                        It.IsAny<CancellationToken>()),
                    Times.Never);
            }
        }

        [Test]
        public void FetchPayloadAsync_RejectsTheReleasePayload_WhenTheIndexerFailsToFetchIt()
        {
            // Arrange
            _indexerConnections
                .Setup(repository => repository.GetByIdAsync(ConnectionAId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new IndexerConnection
                {
                    Id = ConnectionAId,
                    IndexerId = IndexerAId,
                    Name = "A",
                    Enabled = true,
                });
            _indexers
                .Setup(repository => repository.GetByIdAsync(IndexerAId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Indexer { Id = IndexerAId, ProviderType = "indexer-a", Name = "Indexer A" });
            _integrationA
                .Setup(integration => integration.FetchPayloadAsync(
                    It.IsAny<Uri>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("Cardigann tracker login failed."));

            // Act
            var exception = Assert.CatchAsync<ReleasePayloadRejectedException>(async () => await _subject
                .FetchPayloadAsync(ConnectionAId, new Uri("https://tracker.test/download.php?id=7"))
                .ConfigureAwait(false));

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    exception!.Message,
                    Is.EqualTo("The indexer failed to fetch the release payload: Cardigann tracker login failed."));
                Assert.That(exception.Transient, Is.True);
            }
        }
    }
}
