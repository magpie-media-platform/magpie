using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions.Releases;
using Magpie.Abstractions.Repositories;
using Magpie.Core.Caching;
using Magpie.Core.Config;
using Magpie.Core.Releases;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Releases;
using Magpie.Sdk.Integrations;
using Magpie.Sdk.Releases;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Releases;

[TestFixture]
public sealed class ReleaseSearchQuarantineTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly ReleaseSearchPhase[] _routes =
    [
        new() { Request = new ReleaseSearchRequest { Title = "Dune" }, ReleaseFacts = [] },
    ];

    private IndexerConnection _connection = null!;
    private HashSet<Guid> _applicableIndexerIds = null!;
    private ReleaseEvaluationContext _context = null!;
    private List<IndexerConnectionPatch> _patches = null!;
    private List<MagpieEvent> _events = null!;
    private Mock<IIndexerRepository> _indexers = null!;
    private Mock<IIndexerConnectionRepository> _connections = null!;
    private Mock<IIndexerIntegration> _integration = null!;
    private FakeTimeProvider _timeProvider = null!;
    private MemoryCacheStore _cacheStore = null!;
    private MemoryCacheFactory _cacheFactory = null!;
    private ReleaseSearchQueryExecutor _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _connection = new IndexerConnection
        {
            Id = Guid.NewGuid(),
            IndexerId = Guid.NewGuid(),
            Name = "Tracker",
            Enabled = true,
            Status = IntegrationHealthStatus.Healthy,
            LastError = "earlier error",
        };
        _applicableIndexerIds = [_connection.IndexerId];
        _context = new ReleaseEvaluationContext { ContentHierarchyItemId = Guid.NewGuid() };
        _patches = [];
        _events = [];

        _indexers = new Mock<IIndexerRepository>();
        _indexers
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                [new Indexer { Id = _connection.IndexerId, ProviderType = "test-indexer", Name = "Tracker" }]);
        _indexers
            .Setup(repository => repository.PatchConnectionAsync(
                It.IsAny<IndexerConnectionPatch>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .Callback((IndexerConnectionPatch patch, Guid? _, CancellationToken _) => _patches.Add(patch))
            .ReturnsAsync(true);
        _indexers
            .Setup(repository => repository.TryClaimConnectionCheckAsync(
                It.IsAny<Guid>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _connections = new Mock<IIndexerConnectionRepository>();
        _connections
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([_connection]);
        _connections
            .Setup(repository => repository.GetByIdAsync(_connection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_connection);

        var eventBus = new Mock<IEventBus>();
        eventBus
            .Setup(bus => bus.PublishAsync(It.IsAny<MagpieEvent>(), It.IsAny<CancellationToken>()))
            .Callback((MagpieEvent magpieEvent, CancellationToken _) => _events.Add(magpieEvent))
            .Returns(Task.CompletedTask);

        _integration = new Mock<IIndexerIntegration>();
        _integration
            .Setup(integration => integration.SupportsCategories(It.IsAny<IReadOnlyList<string>>()))
            .Returns(true);
        _integration.SetupGet(integration => integration.ProviderType).Returns("test-indexer");
        _integration.SetupGet(integration => integration.SupportsKeywordSearch).Returns(true);
        _integration
            .SetupGet(integration => integration.SearchFacets)
            .Returns([new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "q", "imdbid" }]);
        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _timeProvider = new FakeTimeProvider(Now);
        _cacheStore = new MemoryCacheStore(_timeProvider);
        _cacheFactory = new MemoryCacheFactory(_cacheStore);
        _subject = new ReleaseSearchQueryExecutor(
            _indexers.Object,
            _connections.Object,
            eventBus.Object,
            [_integration.Object],
            [],
            _timeProvider,
            NullLogger<ReleaseSearchQueryExecutor>.Instance,
            Mock.Of<IReleaseEvaluationService>(),
            _cacheFactory,
            [],
            new SearchOptions());
    }

    [TearDown]
    public void TearDown()
    {
        _cacheFactory.Dispose();
        _cacheStore.Dispose();
    }

    [TestCase(IntegrationHealthStatus.Healthy, 0, IntegrationHealthStatus.Degraded, 1, 1)]
    [TestCase(IntegrationHealthStatus.Degraded, 1, IntegrationHealthStatus.Degraded, 2, 0)]
    [TestCase(IntegrationHealthStatus.Degraded, 2, IntegrationHealthStatus.Quarantined, 3, 1)]
    [TestCase(IntegrationHealthStatus.Quarantined, 3, IntegrationHealthStatus.Quarantined, 4, 0)]
    public void ExecutePlanAsync_CountsTheFailure_WhenTheConnectionDoesNotAnswer(
        IntegrationHealthStatus status,
        int consecutiveFailures,
        IntegrationHealthStatus expectedStatus,
        int expectedConsecutiveFailures,
        int expectedEvents)
    {
        // Arrange
        _connection.Status = status;
        _connection.ConsecutiveFailures = consecutiveFailures;
        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Provider unavailable."));

        // Act
        async Task Act() => await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        Assert.ThrowsAsync<InvalidOperationException>(Act);
        var recorded = _patches[^1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded.Id, Is.EqualTo(_connection.Id));
            Assert.That(recorded.Status!.Value, Is.EqualTo(expectedStatus));
            Assert.That(recorded.ConsecutiveFailures!.Value, Is.EqualTo(expectedConsecutiveFailures));
            Assert.That(recorded.LastChecked!.Value, Is.EqualTo(Now));
            Assert.That(recorded.LastError!.Value, Is.EqualTo("provider-error:HttpRequestException"));
            Assert.That(_events, Has.Count.EqualTo(expectedEvents));
        }
    }

    [TestCase(1, 9, 0, IntegrationHealthStatus.Quarantined)]
    [TestCase(0, 9, 0, IntegrationHealthStatus.Degraded)]
    [TestCase(2, 9, 0, IntegrationHealthStatus.Degraded)]
    [TestCase(1, 9, 10, IntegrationHealthStatus.Degraded)]
    public async Task ExecuteAsync_QuarantinesTheConnection_WhenNearlyAllRecentSearchesFail(
        int answers,
        int failures,
        int minutesBeforeTheLastFailure,
        IntegrationHealthStatus expectedStatus)
    {
        // Arrange
        for (var search = 0; search < answers; search++)
        {
            await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);
        }

        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Provider unavailable."));
        for (var search = 1; search < failures; search++)
        {
            await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);
        }

        _timeProvider.Advance(TimeSpan.FromMinutes(minutesBeforeTheLastFailure));

        // Act
        await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        Assert.That(_patches[^1].Status!.Value, Is.EqualTo(expectedStatus));
    }

    [Test]
    public async Task ExecuteAsync_CountsTheAnswersSinceTheRetry_WhenTheConnectionFailsAgain()
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = 3;
        await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);
        _connection.Status = IntegrationHealthStatus.Healthy;
        _connection.ConsecutiveFailures = 0;
        for (var search = 0; search < 5; search++)
        {
            await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);
        }

        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Provider unavailable."));

        // Act
        for (var search = 0; search < 11; search++)
        {
            await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);
        }

        // Assert
        Assert.That(
            _patches.Select(patch => patch.Status!.Value),
            Does.Not.Contain(IntegrationHealthStatus.Quarantined));
    }

    [TestCase(IntegrationHealthStatus.Healthy)]
    [TestCase(IntegrationHealthStatus.Unknown)]
    public async Task ExecuteAsync_CountsTheFailuresAgain_WhenATestOrNewSettingsEndedTheQuarantine(
        IntegrationHealthStatus status)
    {
        // Arrange
        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Provider unavailable."));
        for (var search = 0; search < 10; search++)
        {
            await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);
        }

        _connection.Status = status;

        // Act
        await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        Assert.That(
            _patches.TakeLast(2).Select(patch => patch.Status!.Value),
            Is.EqualTo([IntegrationHealthStatus.Quarantined, IntegrationHealthStatus.Degraded]));
    }

    [TestCase(IntegrationHealthStatus.Degraded, 2, 0)]
    [TestCase(IntegrationHealthStatus.Quarantined, 3, 1)]
    public async Task ExecuteAsync_ClearsTheFailures_OnlyWhenTheRetryAfterACooldownAnswersAmongFailures(
        IntegrationHealthStatus status,
        int consecutiveFailures,
        int expectedClears)
    {
        // Arrange
        _integration
            .SetupSequence(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException())
            .ThrowsAsync(new HttpRequestException())
            .ThrowsAsync(new HttpRequestException())
            .ThrowsAsync(new HttpRequestException())
            .ThrowsAsync(new HttpRequestException())
            .ThrowsAsync(new HttpRequestException())
            .ThrowsAsync(new HttpRequestException())
            .ThrowsAsync(new HttpRequestException())
            .ThrowsAsync(new HttpRequestException())
            .ReturnsAsync([]);
        for (var search = 0; search < 9; search++)
        {
            await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);
        }

        _connection.Status = status;
        _connection.ConsecutiveFailures = consecutiveFailures;

        // Act
        await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        Assert.That(_patches.Count(patch => patch.ConsecutiveFailures!.Value == 0), Is.EqualTo(expectedClears));
    }

    [TestCase(0, 0, 1)]
    [TestCase(1, 299, 0)]
    [TestCase(1, 300, 1)]
    [TestCase(2, 299, 0)]
    public async Task ExecuteAsync_CountsOneFailureEveryFiveMinutes_WhenTheConnectionKeepsFailing(
        int consecutiveFailures,
        int secondsSinceTheLastCheck,
        int expectedPatches)
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Degraded;
        _connection.ConsecutiveFailures = consecutiveFailures;
        _connection.LastChecked = Now.AddSeconds(-secondsSinceTheLastCheck);
        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Provider unavailable."));

        // Act
        await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        Assert.That(_patches, Has.Count.EqualTo(expectedPatches));
    }

    [Test]
    public async Task ExecuteAsync_CountsTheFailure_WhenTheSearchAfterACooldownFails()
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = 3;
        _connection.LastChecked = Now.AddMinutes(-5);
        _connections
            .Setup(repository => repository.GetByIdAsync(_connection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_connection with { LastChecked = Now });
        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Provider unavailable."));

        // Act
        await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_patches, Has.Count.EqualTo(1));
            Assert.That(_patches[0].Status!.Value, Is.EqualTo(IntegrationHealthStatus.Quarantined));
            Assert.That(_patches[0].ConsecutiveFailures!.Value, Is.EqualTo(4));
        }
    }

    [TestCase(3, 5)]
    [TestCase(4, 15)]
    [TestCase(5, 30)]
    [TestCase(6, 60)]
    [TestCase(50, 60)]
    public async Task ExecutePlanAsync_SkipsTheConnectionUntilItsCooldownEnds_WhenItIsQuarantined(
        int consecutiveFailures,
        int cooldownMinutes)
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = consecutiveFailures;
        _connection.LastChecked = Now;

        // Act
        _timeProvider.Advance(TimeSpan.FromMinutes(cooldownMinutes) - TimeSpan.FromSeconds(1));
        var during = await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);
        _timeProvider.Advance(TimeSpan.FromSeconds(1));
        var after = await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(during.ConnectionsAttempted, Is.Zero);
            Assert.That(during.Partial, Is.True);
            Assert.That(
                during.Warning,
                Is.EqualTo("One or more indexers are quarantined. The search is incomplete."));
            Assert.That(after.ConnectionsAttempted, Is.EqualTo(1));
            Assert.That(after.Partial, Is.False);
        }
    }

    [TestCase(false, true, true)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    public async Task ExecutePlanAsync_IsNotPartial_WhenTheQuarantinedConnectionWouldNotBeSearchedAnyway(
        bool enabled,
        bool applicable,
        bool coversTheCategories)
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = 3;
        _connection.LastChecked = Now;
        _connection.Enabled = enabled;
        _applicableIndexerIds = applicable ? _applicableIndexerIds : [];
        _integration
            .Setup(integration => integration.SupportsCategories(It.IsAny<IReadOnlyList<string>>()))
            .Returns(coversTheCategories);

        // Act
        var result = await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        Assert.That(result.Partial, Is.False);
    }

    [TestCase(IntegrationHealthStatus.Degraded, 2)]
    [TestCase(IntegrationHealthStatus.Quarantined, 3)]
    public async Task ExecutePlanAsync_LeavesTheHealthUnchanged_WhenTheConnectionDoesNotCoverTheCategories(
        IntegrationHealthStatus status,
        int consecutiveFailures)
    {
        // Arrange
        _connection.Status = status;
        _connection.ConsecutiveFailures = consecutiveFailures;
        _connection.LastChecked = Now.AddMinutes(-5);
        _integration
            .Setup(integration => integration.SupportsCategories(It.IsAny<IReadOnlyList<string>>()))
            .Returns(false);

        // Act
        var result = await _subject
            .ExecutePlanAsync(_routes, ["movies"], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConnectionsAttempted, Is.Zero);
            Assert.That(result.Partial, Is.False);
            Assert.That(result.Warning, Is.Null);
            Assert.That(_patches, Is.Empty);
            _indexers.Verify(
                repository => repository.TryClaimConnectionCheckAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<DateTime?>(),
                    It.IsAny<DateTime>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task ExecutePlanAsync_ClaimsTheRetryBeforeItSearches_WhenTheCooldownHasEnded()
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = 3;
        _connection.LastChecked = Now.AddMinutes(-5);
        var steps = new List<string>();
        _indexers
            .Setup(repository => repository.TryClaimConnectionCheckAsync(
                _connection.Id,
                Now.AddMinutes(-5),
                Now,
                It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("claim"))
            .ReturnsAsync(true);
        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => steps.Add("search"))
            .ReturnsAsync([]);

        // Act
        await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        Assert.That(steps, Is.EqualTo(["claim", "search"]));
    }

    [Test]
    public async Task ExecutePlanAsync_SkipsTheConnection_WhenAnotherSearchClaimsTheRetry()
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = 3;
        _connection.LastChecked = Now.AddMinutes(-5);
        _indexers
            .Setup(repository => repository.TryClaimConnectionCheckAsync(
                It.IsAny<Guid>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        // Act
        var result = await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConnectionsAttempted, Is.Zero);
            Assert.That(result.Partial, Is.True);
        }
    }

    [Test]
    public async Task ExecutePlanAsync_SearchesTheConnection_WhenTheRetryCannotBeClaimed()
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = 3;
        _connection.LastChecked = Now.AddMinutes(-5);
        _indexers
            .Setup(repository => repository.TryClaimConnectionCheckAsync(
                It.IsAny<Guid>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The database is locked."));

        // Act
        var result = await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        Assert.That(result.ConnectionsSucceeded, Is.EqualTo(1));
    }

    [TestCase(IntegrationHealthStatus.Quarantined, 4, IntegrationHealthStatus.Healthy, null, 1)]
    [TestCase(IntegrationHealthStatus.Degraded, 2, IntegrationHealthStatus.Degraded, "earlier error", 0)]
    public async Task ExecutePlanAsync_ClearsTheFailures_WhenTheConnectionAnswers(
        IntegrationHealthStatus status,
        int consecutiveFailures,
        IntegrationHealthStatus expectedStatus,
        string? expectedError,
        int expectedEvents)
    {
        // Arrange
        _connection.Status = status;
        _connection.ConsecutiveFailures = consecutiveFailures;

        // Act
        await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        var recorded = _patches[^1];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recorded.Status!.Value, Is.EqualTo(expectedStatus));
            Assert.That(recorded.ConsecutiveFailures!.Value, Is.Zero);
            Assert.That(recorded.LastError!.Value, Is.EqualTo(expectedError));
            Assert.That(_events, Has.Count.EqualTo(expectedEvents));
        }
    }

    [TestCase(IntegrationHealthStatus.Healthy, 0)]
    [TestCase(IntegrationHealthStatus.Degraded, 2)]
    public async Task ExecutePlanAsync_DegradesTheConnectionWithoutCountingAFailure_WhenOnlySomeRequestsFail(
        IntegrationHealthStatus status,
        int consecutiveFailures)
    {
        // Arrange
        _connection.Status = status;
        _connection.ConsecutiveFailures = consecutiveFailures;
        _connection.LastChecked = Now;
        _integration
            .SetupSequence(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Provider unavailable."))
            .ReturnsAsync([]);
        var routes = new[]
        {
            new ReleaseSearchPhase
            {
                Request = new ReleaseSearchRequest { IdSearchParameter = "imdbid", IdSearchValue = "tt1160419" },
                ReleaseFacts = [],
            },
            new ReleaseSearchPhase { Request = new ReleaseSearchRequest { Title = "Dune" }, ReleaseFacts = [] },
        };

        // Act
        var result = await _subject
            .ExecutePlanAsync(routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Partial, Is.True);
            Assert.That(_patches, Has.Count.EqualTo(1));
            Assert.That(_patches[0].Status!.Value, Is.EqualTo(IntegrationHealthStatus.Degraded));
            Assert.That(_patches[0].ConsecutiveFailures!.Value, Is.Zero);
            Assert.That(_patches[0].LastError!.Value, Is.EqualTo("provider-error:HttpRequestException"));
        }
    }

    [Test]
    public async Task ExecutePlanAsync_KeepsTheFailures_WhenTheAnswerComesFromTheCache()
    {
        // Arrange
        await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);
        _connection.Status = IntegrationHealthStatus.Degraded;
        _connection.ConsecutiveFailures = 2;

        // Act
        var result = await _subject
            .ExecutePlanAsync(_routes, [], _applicableIndexerIds, _context, automatic: true, maximumResults: 20)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ConnectionsSucceeded, Is.EqualTo(1));
            Assert.That(_patches, Is.Empty);
            _integration.Verify(
                integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()),
                Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_DoesNotQuarantineTheConnection_WhenOneOfTwoParallelSearchesAnswers()
    {
        // Arrange
        _connections
            .Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [_connection with { }]);
        _connections
            .Setup(repository => repository.GetByIdAsync(_connection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _connection);
        _indexers
            .Setup(repository => repository.PatchConnectionAsync(
                It.IsAny<IndexerConnectionPatch>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .Callback((IndexerConnectionPatch patch, Guid? _, CancellationToken _) => _connection = _connection with
            {
                Status = patch.Status!.Value,
                LastChecked = patch.LastChecked!.Value,
                ConsecutiveFailures = patch.ConsecutiveFailures!.Value,
            })
            .ReturnsAsync(true);
        var statuses = new List<IntegrationHealthStatus>();

        // Act
        for (var round = 0; round < 4; round++)
        {
            var failure = new TaskCompletionSource<IEnumerable<Release>>();
            var answer = new TaskCompletionSource<IEnumerable<Release>>();
            _integration
                .SetupSequence(integration => integration.SearchAsync(
                    It.IsAny<ReleaseSearchRequest>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(),
                    It.IsAny<CancellationToken>()))
                .Returns(failure.Task)
                .Returns(answer.Task);
            var failing = _subject.ExecuteAsync(_routes, [], _applicableIndexerIds);
            var answering = _subject.ExecuteAsync(_routes, [], _applicableIndexerIds);
            failure.SetException(new HttpRequestException("Provider unavailable."));
            await failing.ConfigureAwait(false);
            answer.SetResult([]);
            await answering.ConfigureAwait(false);
            statuses.Add(_connection.Status);
            _timeProvider.Advance(TimeSpan.FromMinutes(30));
        }

        // Assert
        Assert.That(statuses, Is.All.EqualTo(IntegrationHealthStatus.Degraded));
    }

    [TestCase(false, IntegrationHealthStatus.Quarantined, 3)]
    [TestCase(false, IntegrationHealthStatus.Stabilizing, 2)]
    [TestCase(true, IntegrationHealthStatus.Degraded, 0)]
    [TestCase(true, IntegrationHealthStatus.Quarantined, 3)]
    [TestCase(true, IntegrationHealthStatus.Unhealthy, 3)]
    public async Task ExecuteAsync_RecordsNothing_WhenTheConnectionChangedDuringTheSearch(
        bool answers,
        IntegrationHealthStatus currentStatus,
        int currentConsecutiveFailures)
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Degraded;
        _connection.ConsecutiveFailures = 2;
        _connections
            .Setup(repository => repository.GetByIdAsync(_connection.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_connection with
            {
                Status = currentStatus,
                ConsecutiveFailures = currentConsecutiveFailures,
            });
        _integration
            .Setup(integration => integration.SearchAsync(
                It.IsAny<ReleaseSearchRequest>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .Returns(answers
                ? Task.FromResult<IEnumerable<Release>>([])
                : Task.FromException<IEnumerable<Release>>(new HttpRequestException("Provider unavailable.")));

        // Act
        await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_patches, Is.Empty);
            Assert.That(_events, Is.Empty);
        }
    }

    [Test]
    public async Task ExecuteAsync_RecordsNothing_WhenNoIntegrationIsAvailable()
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Degraded;
        _connection.ConsecutiveFailures = 2;
        _integration.SetupGet(integration => integration.ProviderType).Returns("another-indexer");

        // Act
        var result = await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        var outcome = result.Single().Connections.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Attempted, Is.False);
            Assert.That(outcome.Error, Is.EqualTo("provider-error:InvalidOperationException"));
            Assert.That(_patches, Is.Empty);
            Assert.That(_events, Is.Empty);
        }
    }

    [Test]
    public async Task ExecuteAsync_ReportsTheReason_WhenTheConnectionIsQuarantined()
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = 3;
        _connection.LastChecked = Now;

        // Act
        var result = await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        var outcome = result.Single().Connections.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcome.Attempted, Is.False);
            Assert.That(outcome.SkippedReason, Is.EqualTo("quarantined"));
            Assert.That(_patches, Is.Empty);
        }
    }

    [Test]
    public async Task ExecuteAsync_LiftsTheQuarantine_WhenTheConnectionAnswersAfterItsCooldown()
    {
        // Arrange
        _connection.Status = IntegrationHealthStatus.Quarantined;
        _connection.ConsecutiveFailures = 3;
        _connection.LastChecked = Now.AddMinutes(-5);

        // Act
        await _subject.ExecuteAsync(_routes, [], _applicableIndexerIds).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_patches, Has.Count.EqualTo(1));
            Assert.That(_patches[0].Status!.Value, Is.EqualTo(IntegrationHealthStatus.Healthy));
            Assert.That(_patches[0].ConsecutiveFailures!.Value, Is.Zero);
        }
    }
}
