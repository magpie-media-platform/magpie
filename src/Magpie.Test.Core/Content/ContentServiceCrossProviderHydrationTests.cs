using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions.Content;
using Magpie.Abstractions.Jobs;
using Magpie.Abstractions.Repositories;
using Magpie.Core;
using Magpie.Core.Content;
using Magpie.Core.Repositories;
using Magpie.Data;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Sdk.Content;
using Magpie.Sdk.Jobs;
using Magpie.Sdk.Services;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Content;

[TestFixture]
public sealed class ContentServiceCrossProviderHydrationTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
    private MagpieDbContext _context = null!;
    private SqliteConnection _template = null!;
    private TransactionManager _transactions = null!;
    private AuditRecordRepository _audit = null!;
    private MetadataContainerRepository _metadata = null!;
    private ContentRepository _content = null!;
    private ContentHierarchyItemRepository _hierarchy = null!;
    private Mock<IContentTypeRegistry> _registry = null!;
    private ChildHierarchyDefinition _artist = null!;
    private ChildHierarchyDefinition _album = null!;
    private ChildHierarchyDefinition _track = null!;
    private RootFolder _musicRootFolder = null!;
    private Mock<IContentHierarchyMetadataPathProvider> _musicProvider = null!;
    private ContentService _musicSubject = null!;

    [OneTimeSetUp]
    public void CreateTemplate()
    {
        _template = new SqliteConnection("Data Source=:memory:");
        _template.Open();
        using var context = new MagpieDbContext(new DbContextOptionsBuilder<MagpieDbContext>()
            .UseSqlite(_template)
            .Options);
        context.Database.EnsureCreated();
    }

    [OneTimeTearDown]
    public void DisposeTemplate()
    {
        _template.Dispose();
    }

    [SetUp]
    public async Task SetUp()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync().ConfigureAwait(false);
        _template.BackupDatabase(connection);
        _context = new MagpieDbContext(new DbContextOptionsBuilder<MagpieDbContext>()
            .UseSqlite(connection, contextOwnsConnection: true).Options);
        _musicRootFolder = new RootFolder
        {
            Id = Guid.NewGuid(),
            Name = "Music",
            Path = "music",
            ContentType = "music"
        };
        _context.RootFolders.AddRange(
            _musicRootFolder,
            new RootFolder { Id = Guid.NewGuid(), Name = "TV", Path = "tv", ContentType = "tv" },
            new RootFolder { Id = Guid.NewGuid(), Name = "Books", Path = "books", ContentType = "book" });
        await _context.SaveChangesAsync().ConfigureAwait(false);
        _context.ChangeTracker.Clear();
        _transactions = new TransactionManager(_context, NullLogger<TransactionManager>.Instance);
        var events = Mock.Of<IEventBus>();
        _audit = new AuditRecordRepository(
            _context,
            events,
            NullLogger<AuditRecordRepository>.Instance,
            _transactions,
            Mock.Of<IJobExecutionScopeFactory>(),
            _time);
        _registry = new Mock<IContentTypeRegistry>();
        _registry
            .Setup(registry => registry.GetRootLevelSlug(It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string _, string? levelSlug) => levelSlug!);
        _registry
            .Setup(registry => registry.GetChildLevels(It.IsAny<string>(), It.IsAny<string>()))
            .Returns([]);
        _metadata = new MetadataContainerRepository(
            _context,
            _audit,
            Mock.Of<ISubjectRepository>(),
            _transactions,
            NullLogger<MetadataContainerRepository>.Instance,
            _time);
        _content = new ContentRepository(
            _context,
            _transactions,
            events,
            _time,
            NullLogger<ContentRepository>.Instance,
            _registry.Object,
            Mock.Of<IFileSystem>(),
            _audit);
        _hierarchy = new ContentHierarchyItemRepository(
            _context,
            _audit,
            _transactions,
            _metadata,
            _registry.Object,
            events,
            NullLogger<ContentHierarchyItemRepository>.Instance,
            _time,
            _content);

        _registry.Setup(registry => registry.GetDefinitionFor("music")).Returns(new ContentTypeDefinition
        {
            Slug = "music",
            DisplayName = "Music",
            LevelDefinitions =
            [
                new() { Slug = "artist", DisplayName = "Artist", CustomMetadataFields = [] },
                new() { Slug = "album", ParentSlug = "artist", DisplayName = "Album", CustomMetadataFields = [] },
                new() { Slug = "track", ParentSlug = "album", DisplayName = "Track", CustomMetadataFields = [] }
            ]
        });
        _artist = new ChildHierarchyDefinition
        {
            Level = "artist",
            Slug = "artist-id",
            Name = "artist",
            InitialContribution = new MetadataContribution
            {
                ProviderType = "musicbrainz",
                Title = "artist",
                ExternalIds = { new ExternalId { Source = "musicbrainz", Value = "artist-id" } }
            }
        };
        _album = new ChildHierarchyDefinition
        {
            Level = "album",
            Slug = "album-id",
            Name = "album",
            InitialContribution = new MetadataContribution
            {
                ProviderType = "musicbrainz",
                Title = "album",
                ExternalIds = { new ExternalId { Source = "musicbrainz", Value = "album-id" } }
            }
        };
        _track = new ChildHierarchyDefinition
        {
            Level = "track",
            Slug = "track-id",
            Name = "track",
            InitialContribution = new MetadataContribution
            {
                ProviderType = "musicbrainz",
                Title = "track",
                ExternalIds =
                {
                    new ExternalId { Source = "musicbrainz", Value = "track-id" },
                    new ExternalId { Source = "musicbrainz", Value = "recording-id", Ordinal = 1 }
                }
            }
        };
        _musicProvider = new Mock<IContentHierarchyMetadataPathProvider>();
        _musicProvider.SetupGet(provider => provider.ProviderType).Returns("musicbrainz");
        _musicProvider.SetupGet(provider => provider.SupportedContentTypes).Returns(["music"]);
        _musicProvider
            .Setup(provider => provider.GetHierarchyPathAsync(
                "music", "album", "musicbrainz", "album-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync([_artist, _album]);
        _musicProvider
            .Setup(provider => provider.GetHierarchyPathAsync(
                "music", "track", "musicbrainz", "recording-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync([_artist, _album, _track]);
        var musicRootFolders = new Mock<IRootFolderRepository>();
        musicRootFolders
            .Setup(repository => repository.GetByIdAsync(_musicRootFolder.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_musicRootFolder);
        _musicSubject = new ContentService(
            _hierarchy,
            _content,
            _audit,
            musicRootFolders.Object,
            Mock.Of<IQualityTierListRepository>(),
            _metadata,
            [_musicProvider.Object],
            Mock.Of<IDownloadRepository>(),
            Mock.Of<IDownloadClientRepository>(),
            [],
            _transactions,
            _registry.Object,
            Mock.Of<IContentFileService>(),
            _time,
            NullLogger<ContentService>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _context.Dispose();
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_AddsTheTrackBelowUnmonitoredParents_WhenTheLibraryHasNoParents()
    {
        // Arrange
        var wishlistId = Guid.NewGuid();

        // Act
        var track = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "recording-id", "music", "track", _musicRootFolder.Id, true,
            null, wishlistId, ["selected"], null).ConfigureAwait(false);

        // Assert
        var lineage = await _hierarchy.GetLineageAsync(track!.Id).ConfigureAwait(false);
        var parents = lineage.Skip(1).ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(lineage.Select(item => item.Level), Is.EqualTo(["track", "album", "artist"]));
            Assert.That(track.EffectiveRootFolderId, Is.EqualTo(_musicRootFolder.Id));
            Assert.That(track.Monitoring, Is.EqualTo(MonitoringMode.Monitored));
            Assert.That(track.ContentItem!.RequestedViaWishlistId, Is.EqualTo(wishlistId));
            Assert.That(track.Settings, Does.Not.ContainKey("content.metadata.addedAsParent"));
            Assert.That(
                parents.Select(item => item.Monitoring),
                Is.All.EqualTo(MonitoringMode.Unmonitored));
            Assert.That(
                parents.Select(item => item.Settings.ContainsKey("content.metadata.addedAsParent")),
                Is.All.True);
        }
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_ReusesTheAlbum_WhenTheLibraryContainsIt()
    {
        // Arrange
        var album = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "album-id", "music", "album", null, true,
            null, null, null, null).ConfigureAwait(false);
        _context.ChangeTracker.Clear();

        // Act
        var track = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "recording-id", "music", "track", null, false,
            null, null, null, null).ConfigureAwait(false);

        // Assert
        var reused = await _hierarchy.GetByIdAsync(album!.Id).ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(track!.ParentId, Is.EqualTo(album.Id));
            Assert.That(track.Monitoring, Is.EqualTo(MonitoringMode.Unmonitored));
            Assert.That(reused!.Monitoring, Is.EqualTo(MonitoringMode.Monitored));
            Assert.That(
                await _context.ContentHierarchyItems.CountAsync().ConfigureAwait(false),
                Is.EqualTo(3));
        }
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_ReturnsTheSameTrack_WhenTheTrackIsAddedAgain()
    {
        // Arrange
        var first = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "recording-id", "music", "track", null, true,
            null, null, null, null).ConfigureAwait(false);
        _context.ChangeTracker.Clear();

        // Act
        var second = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "recording-id", "music", "track", null, false,
            null, null, null, null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second!.Id, Is.EqualTo(first!.Id));
            Assert.That(second.Monitoring, Is.EqualTo(MonitoringMode.Monitored));
        }
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_MonitorsTheAlbum_WhenOnlyTheSystemDefaultApplies()
    {
        // Act
        var album = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "album-id", "music", "album", _musicRootFolder.Id, null,
            null, null, null, null).ConfigureAwait(false);

        // Assert
        Assert.That(album!.Monitoring, Is.EqualTo(MonitoringMode.Monitored));
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_UsesTheDefaultOfTheEffectiveRootFolder_WhenNoFolderIsGiven()
    {
        // Arrange
        _musicRootFolder.DefaultMonitoring = MonitoringMode.Unmonitored;

        // Act
        var album = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "album-id", "music", "album", null, null,
            null, null, null, null).ConfigureAwait(false);

        // Assert
        Assert.That(album!.Monitoring, Is.EqualTo(MonitoringMode.Unmonitored));
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_AppliesTheRequest_WhenTheAlbumWasOnlyAddedAsAParent()
    {
        // Arrange
        var track = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "recording-id", "music", "track", null, true,
            null, null, null, null).ConfigureAwait(false);
        _context.ChangeTracker.Clear();

        // Act
        var album = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "album-id", "music", "album", _musicRootFolder.Id, true,
            null, null, ["wanted"], null).ConfigureAwait(false);

        // Assert
        var tagged = await _hierarchy.QueryAsync(
            new ContentHierarchyItemCriteria { Ids = [album!.Id] },
            new() { PageNumber = 1, PageSize = 1 },
            sort: null).ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(album.Id, Is.EqualTo(track!.ParentId));
            Assert.That(album.Monitoring, Is.EqualTo(MonitoringMode.Monitored));
            Assert.That(album.RootFolderId, Is.EqualTo(_musicRootFolder.Id));
            Assert.That(tagged.Items.Single().Tags, Is.EqualTo(["wanted"]));
            Assert.That(album.PendingMetadataRefresh, Is.True);
            Assert.That(album.Settings, Does.Not.ContainKey("content.metadata.addedAsParent"));
        }
    }

    [Test]
    public async Task HydrateWithDescendantsFromExternalIdAsync_AppliesTheRequest_WhenTheArtistWasOnlyAddedAsAParent()
    {
        // Arrange
        _registry
            .Setup(registry => registry.GetChildLevels("music", "artist"))
            .Returns([new() { Slug = "album", DisplayName = "Album", CustomMetadataFields = [] }]);
        await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "album-id", "music", "album", null, true,
            null, null, null, null).ConfigureAwait(false);
        _context.ChangeTracker.Clear();

        // Act
        var artist = await _musicSubject.HydrateWithDescendantsFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "artist-id", "music", "artist", _musicRootFolder.Id, true,
            null, null, null, null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(artist!.Value.Root.Monitoring, Is.EqualTo(MonitoringMode.Monitored));
            Assert.That(artist.Value.Root.RootFolderId, Is.EqualTo(_musicRootFolder.Id));
            Assert.That(artist.Value.Root.Settings, Does.Not.ContainKey("content.metadata.addedAsParent"));
        }
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_CreatesNothing_WhenTheProviderOmitsTheAlbum()
    {
        // Arrange
        _musicProvider
            .Setup(provider => provider.GetHierarchyPathAsync(
                "music", "track", "musicbrainz", "recording-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync([_artist, _track]);

        // Act
        Assert.ThrowsAsync<InvalidOperationException>(() => _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "recording-id", "music", "track", null, true, null, null, null, null));

        // Assert
        Assert.That(await _context.ContentHierarchyItems.AnyAsync().ConfigureAwait(false), Is.False);
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_CreatesNothing_WhenTheProviderReturnsAnotherTrack()
    {
        // Arrange
        _musicProvider
            .Setup(provider => provider.GetHierarchyPathAsync(
                "music", "track", "musicbrainz", "other-id", It.IsAny<CancellationToken>()))
            .ReturnsAsync([_artist, _album, _track]);

        // Act
        Assert.ThrowsAsync<InvalidOperationException>(() => _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "other-id", "music", "track", null, true, null, null, null, null));

        // Assert
        Assert.That(await _context.ContentHierarchyItems.AnyAsync().ConfigureAwait(false), Is.False);
    }

    [Test]
    public async Task FindByExternalIdentitiesAsync_FindsTheTrackOnlyAtItsLevel_WhenTheLevelsShareASource()
    {
        // Arrange
        var track = await _musicSubject.HydrateFromExternalIdAsync(
            "musicbrainz", "musicbrainz", "recording-id", "music", "track", null, true,
            null, null, null, null).ConfigureAwait(false);

        // Act
        var matches = await _hierarchy.FindByExternalIdentitiesAsync(
            [
                ("music", "track", "musicbrainz", "recording-id"),
                ("music", "artist", "musicbrainz", "recording-id")
            ]).ConfigureAwait(false);

        // Assert
        Assert.That(matches.Values, Is.EqualTo([track!.Id]));
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_ReturnsTheExistingItemUnchanged_WhenAFetchedIdentityMatches()
    {
        // Arrange
        var existing = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            Name = "Firefly",
            Slug = "tvmaze-180",
            ContentType = "tv",
            Level = "show",
            Monitoring = MonitoringMode.Monitored,
            Path = "Firefly (2002)",
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            MetadataContainer = new()
            {
                Id = Guid.NewGuid(),
                Contributions =
                {
                    new MetadataContribution
                    {
                        ProviderType = "seed",
                        Title = "Firefly",
                        ExternalIds =
                        {
                            new ExternalId { Source = "tvmaze", Value = "180", Ordinal = 0 },
                            new ExternalId { Source = "imdb", Value = "tt0303461", Ordinal = 1 },
                        },
                    },
                },
            },
        };
        _context.ContentHierarchyItems.Add(existing);
        await _context.SaveChangesAsync().ConfigureAwait(false);
        _context.ChangeTracker.Clear();
        existing.MetadataContainerId = existing.MetadataContainer.Id;
        var provider = new Mock<IContentHierarchyMetadataProvider>();
        provider.SetupGet(item => item.ProviderType).Returns("wikidata");
        provider.SetupGet(item => item.SupportedContentTypes).Returns(["tv"]);
        provider
            .Setup(item => item.TryGetMetadataAsync(It.IsAny<MetadataFetchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ContentHierarchyMetadataResult
            {
                Contribution = new MetadataContribution
                {
                    ProviderType = "wikidata",
                    Title = "Firefly",
                    ExternalIds =
                    {
                        new ExternalId { Source = "wikidata", Value = "Q11622", Ordinal = 0 },
                        new ExternalId { Source = "imdb", Value = "tt0303461", Ordinal = 1 },
                    },
                },
            });
        var subject = new ContentService(
            _hierarchy,
            _content,
            _audit,
            Mock.Of<IRootFolderRepository>(),
            Mock.Of<IQualityTierListRepository>(),
            _metadata,
            [provider.Object],
            Mock.Of<IDownloadRepository>(),
            Mock.Of<IDownloadClientRepository>(),
            [],
            _transactions,
            _registry.Object,
            Mock.Of<IContentFileService>(),
            _time,
            NullLogger<ContentService>.Instance);

        // Act
        var result = await subject.HydrateFromExternalIdAsync(
            "wikidata",
            "wikidata",
            "Q11622",
            "tv",
            "show",
            rootFolderId: null,
            monitoring: false,
            qualityTierListId: null,
            requestedViaWishlistId: null,
            tags: ["added"],
            actingUserId: null).ConfigureAwait(false);

        // Assert
        _context.ChangeTracker.Clear();
        var items = await _context.ContentHierarchyItems.ToListAsync().ConfigureAwait(false);
        var contributions = await _context.MetadataContributions
            .Where(contribution => contribution.MetadataContainerId == existing.MetadataContainerId)
            .CountAsync()
            .ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.Id, Is.EqualTo(existing.Id));
            Assert.That(items, Has.Count.EqualTo(1));
            Assert.That(items[0].Slug, Is.EqualTo("tvmaze-180"));
            Assert.That(items[0].Monitoring, Is.EqualTo(MonitoringMode.Monitored));
            Assert.That(items[0].Path, Is.EqualTo("Firefly (2002)"));
            Assert.That(contributions, Is.EqualTo(1));
        }
    }

    [TestCase("tvmaze-180", "wikidata", "Q11622", "tvmaze-180")]
    [TestCase("TVmaze-180", "tvmaze", "180", "tvmaze-180")]
    public async Task HydrateFromExternalIdAsync_ChangesTheSlugOnlyForTheSameProvider_WhenTheItemIsAddedAgain(
        string storedSlug,
        string providerType,
        string externalId,
        string expectedSlug)
    {
        // Arrange
        var existing = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            Name = "Firefly",
            Slug = storedSlug,
            ContentType = "tv",
            Level = "show",
            Monitoring = MonitoringMode.Monitored,
            Path = "Firefly (2002)",
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            MetadataContainer = new()
            {
                Id = Guid.NewGuid(),
                Contributions =
                {
                    new MetadataContribution
                    {
                        ProviderType = "seed",
                        Title = "Firefly",
                        ExternalIds =
                        {
                            new ExternalId { Source = "tvmaze", Value = "180", Ordinal = 0 },
                            new ExternalId { Source = "wikidata", Value = "Q11622", Ordinal = 1 },
                        },
                    },
                },
            },
        };
        _context.ContentHierarchyItems.Add(existing);
        await _context.SaveChangesAsync().ConfigureAwait(false);
        _context.ChangeTracker.Clear();
        existing.MetadataContainerId = existing.MetadataContainer.Id;
        var provider = new Mock<IContentHierarchyMetadataProvider>();
        provider.SetupGet(item => item.ProviderType).Returns(providerType);
        provider.SetupGet(item => item.SupportedContentTypes).Returns(["tv"]);
        provider
            .Setup(item => item.TryGetMetadataAsync(It.IsAny<MetadataFetchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ContentHierarchyMetadataResult
            {
                Contribution = new MetadataContribution
                {
                    ProviderType = providerType,
                    Title = "Firefly",
                    ExternalIds =
                    {
                        new ExternalId { Source = providerType, Value = externalId, Ordinal = 0 },
                    },
                },
            });
        var subject = new ContentService(
            _hierarchy,
            _content,
            _audit,
            Mock.Of<IRootFolderRepository>(),
            Mock.Of<IQualityTierListRepository>(),
            _metadata,
            [provider.Object],
            Mock.Of<IDownloadRepository>(),
            Mock.Of<IDownloadClientRepository>(),
            [],
            _transactions,
            _registry.Object,
            Mock.Of<IContentFileService>(),
            _time,
            NullLogger<ContentService>.Instance);

        // Act
        var result = await subject.HydrateFromExternalIdAsync(
            providerType,
            providerType,
            externalId,
            "tv",
            "show",
            rootFolderId: null,
            monitoring: false,
            qualityTierListId: null,
            requestedViaWishlistId: null,
            tags: null,
            actingUserId: null).ConfigureAwait(false);

        // Assert
        _context.ChangeTracker.Clear();
        var items = await _context.ContentHierarchyItems.ToListAsync().ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result?.Id, Is.EqualTo(existing.Id));
            Assert.That(items, Has.Count.EqualTo(1));
            Assert.That(items[0].Slug, Is.EqualTo(expectedSlug));
        }
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_CreatesASeparateItem_WhenTheSharedIdentityIsOnAnotherLevel()
    {
        // Arrange
        var existing = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            Name = "Firefly",
            Slug = "openlibrary-ol1w",
            ContentType = "book",
            Level = "ebook",
            Monitoring = MonitoringMode.Monitored,
            Path = "Firefly (2002)",
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            MetadataContainer = new()
            {
                Id = Guid.NewGuid(),
                Contributions =
                {
                    new MetadataContribution
                    {
                        ProviderType = "seed",
                        Title = "Firefly",
                        ExternalIds =
                        {
                            new ExternalId { Source = "openlibrary", Value = "OL1W", Ordinal = 0 },
                            new ExternalId { Source = "goodreads", Value = "1", Ordinal = 1 },
                        },
                    },
                },
            },
        };
        _context.ContentHierarchyItems.Add(existing);
        await _context.SaveChangesAsync().ConfigureAwait(false);
        _context.ChangeTracker.Clear();
        existing.MetadataContainerId = existing.MetadataContainer.Id;
        var provider = new Mock<IContentHierarchyMetadataProvider>();
        provider.SetupGet(item => item.ProviderType).Returns("other");
        provider.SetupGet(item => item.SupportedContentTypes).Returns(["book"]);
        provider
            .Setup(item => item.TryGetMetadataAsync(It.IsAny<MetadataFetchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ContentHierarchyMetadataResult
            {
                Contribution = new MetadataContribution
                {
                    ProviderType = "other",
                    Title = "Firefly",
                    ExternalIds =
                    {
                        new ExternalId { Source = "other", Value = "9", Ordinal = 0 },
                        new ExternalId { Source = "goodreads", Value = "1", Ordinal = 1 },
                    },
                },
            });
        var subject = new ContentService(
            _hierarchy,
            _content,
            _audit,
            Mock.Of<IRootFolderRepository>(),
            Mock.Of<IQualityTierListRepository>(),
            _metadata,
            [provider.Object],
            Mock.Of<IDownloadRepository>(),
            Mock.Of<IDownloadClientRepository>(),
            [],
            _transactions,
            _registry.Object,
            Mock.Of<IContentFileService>(),
            _time,
            NullLogger<ContentService>.Instance);

        // Act
        var result = await subject.HydrateFromExternalIdAsync(
            "other",
            "other",
            "9",
            "book",
            "audiobook",
            rootFolderId: null,
            monitoring: false,
            qualityTierListId: null,
            requestedViaWishlistId: null,
            tags: null,
            actingUserId: null).ConfigureAwait(false);

        // Assert
        Assert.That(result?.Id, Is.Not.Null.And.Not.EqualTo(existing.Id));
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_CreatesASeparateItem_WhenTheSharedValueHasAnotherSource()
    {
        // Arrange
        var existing = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            Name = "Firefly",
            Slug = "tvmaze-180",
            ContentType = "tv",
            Level = "show",
            Monitoring = MonitoringMode.Monitored,
            Path = "Firefly (2002)",
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            MetadataContainer = new()
            {
                Id = Guid.NewGuid(),
                Contributions =
                {
                    new MetadataContribution
                    {
                        ProviderType = "seed",
                        Title = "Firefly",
                        ExternalIds =
                        {
                            new ExternalId { Source = "tvmaze", Value = "180", Ordinal = 0 },
                        },
                    },
                },
            },
        };
        _context.ContentHierarchyItems.Add(existing);
        await _context.SaveChangesAsync().ConfigureAwait(false);
        _context.ChangeTracker.Clear();
        existing.MetadataContainerId = existing.MetadataContainer.Id;
        var provider = new Mock<IContentHierarchyMetadataProvider>();
        provider.SetupGet(item => item.ProviderType).Returns("wikidata");
        provider.SetupGet(item => item.SupportedContentTypes).Returns(["tv"]);
        provider
            .Setup(item => item.TryGetMetadataAsync(It.IsAny<MetadataFetchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ContentHierarchyMetadataResult
            {
                Contribution = new MetadataContribution
                {
                    ProviderType = "wikidata",
                    Title = "Firefly",
                    ExternalIds =
                    {
                        new ExternalId { Source = "wikidata", Value = "Q1", Ordinal = 0 },
                        new ExternalId { Source = "tvdb", Value = "180", Ordinal = 1 },
                    },
                },
            });
        var subject = new ContentService(
            _hierarchy,
            _content,
            _audit,
            Mock.Of<IRootFolderRepository>(),
            Mock.Of<IQualityTierListRepository>(),
            _metadata,
            [provider.Object],
            Mock.Of<IDownloadRepository>(),
            Mock.Of<IDownloadClientRepository>(),
            [],
            _transactions,
            _registry.Object,
            Mock.Of<IContentFileService>(),
            _time,
            NullLogger<ContentService>.Instance);

        // Act
        var result = await subject.HydrateFromExternalIdAsync(
            "wikidata",
            "wikidata",
            "Q1",
            "tv",
            "show",
            rootFolderId: null,
            monitoring: false,
            qualityTierListId: null,
            requestedViaWishlistId: null,
            tags: null,
            actingUserId: null).ConfigureAwait(false);

        // Assert
        Assert.That(result?.Id, Is.Not.Null.And.Not.EqualTo(existing.Id));
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_CreatesASeparateItem_WhenSourcesAndValuesMatchOnlyAcrossPairs()
    {
        // Arrange
        var existing = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            Name = "Firefly",
            Slug = "tvmaze-180",
            ContentType = "tv",
            Level = "show",
            Monitoring = MonitoringMode.Monitored,
            Path = "Firefly (2002)",
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            MetadataContainer = new()
            {
                Id = Guid.NewGuid(),
                Contributions =
                {
                    new MetadataContribution
                    {
                        ProviderType = "seed",
                        Title = "Firefly",
                        ExternalIds =
                        {
                            new ExternalId { Source = "tvmaze", Value = "180", Ordinal = 0 },
                            new ExternalId { Source = "imdb", Value = "tt1", Ordinal = 1 },
                        },
                    },
                },
            },
        };
        _context.ContentHierarchyItems.Add(existing);
        await _context.SaveChangesAsync().ConfigureAwait(false);
        _context.ChangeTracker.Clear();
        existing.MetadataContainerId = existing.MetadataContainer.Id;
        var provider = new Mock<IContentHierarchyMetadataProvider>();
        provider.SetupGet(item => item.ProviderType).Returns("wikidata");
        provider.SetupGet(item => item.SupportedContentTypes).Returns(["tv"]);
        provider
            .Setup(item => item.TryGetMetadataAsync(It.IsAny<MetadataFetchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ContentHierarchyMetadataResult
            {
                Contribution = new MetadataContribution
                {
                    ProviderType = "wikidata",
                    Title = "Firefly",
                    ExternalIds =
                    {
                        new ExternalId { Source = "wikidata", Value = "Q3", Ordinal = 0 },
                        new ExternalId { Source = "tvmaze", Value = "tt1", Ordinal = 1 },
                        new ExternalId { Source = "imdb", Value = "180", Ordinal = 2 },
                    },
                },
            });
        var subject = new ContentService(
            _hierarchy,
            _content,
            _audit,
            Mock.Of<IRootFolderRepository>(),
            Mock.Of<IQualityTierListRepository>(),
            _metadata,
            [provider.Object],
            Mock.Of<IDownloadRepository>(),
            Mock.Of<IDownloadClientRepository>(),
            [],
            _transactions,
            _registry.Object,
            Mock.Of<IContentFileService>(),
            _time,
            NullLogger<ContentService>.Instance);

        // Act
        var result = await subject.HydrateFromExternalIdAsync(
            "wikidata",
            "wikidata",
            "Q3",
            "tv",
            "show",
            rootFolderId: null,
            monitoring: false,
            qualityTierListId: null,
            requestedViaWishlistId: null,
            tags: null,
            actingUserId: null).ConfigureAwait(false);

        // Assert
        Assert.That(result?.Id, Is.Not.Null.And.Not.EqualTo(existing.Id));
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_CreatesASeparateItem_WhenOnlyTheTitleMatches()
    {
        // Arrange
        var existing = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            Name = "Firefly",
            Slug = "tvmaze-180",
            ContentType = "tv",
            Level = "show",
            Monitoring = MonitoringMode.Monitored,
            Path = "Firefly (2002)",
            CreatedAt = _time.GetUtcNow().UtcDateTime,
            MetadataContainer = new()
            {
                Id = Guid.NewGuid(),
                Contributions =
                {
                    new MetadataContribution
                    {
                        ProviderType = "seed",
                        Title = "Firefly",
                        ExternalIds =
                        {
                            new ExternalId { Source = "tvmaze", Value = "180", Ordinal = 0 },
                        },
                    },
                },
            },
        };
        _context.ContentHierarchyItems.Add(existing);
        await _context.SaveChangesAsync().ConfigureAwait(false);
        _context.ChangeTracker.Clear();
        existing.MetadataContainerId = existing.MetadataContainer.Id;
        var provider = new Mock<IContentHierarchyMetadataProvider>();
        provider.SetupGet(item => item.ProviderType).Returns("wikidata");
        provider.SetupGet(item => item.SupportedContentTypes).Returns(["tv"]);
        provider
            .Setup(item => item.TryGetMetadataAsync(It.IsAny<MetadataFetchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ContentHierarchyMetadataResult
            {
                Contribution = new MetadataContribution
                {
                    ProviderType = "wikidata",
                    Title = "Firefly",
                    ExternalIds =
                    {
                        new ExternalId { Source = "wikidata", Value = "Q2", Ordinal = 0 },
                    },
                },
            });
        var subject = new ContentService(
            _hierarchy,
            _content,
            _audit,
            Mock.Of<IRootFolderRepository>(),
            Mock.Of<IQualityTierListRepository>(),
            _metadata,
            [provider.Object],
            Mock.Of<IDownloadRepository>(),
            Mock.Of<IDownloadClientRepository>(),
            [],
            _transactions,
            _registry.Object,
            Mock.Of<IContentFileService>(),
            _time,
            NullLogger<ContentService>.Instance);

        // Act
        var result = await subject.HydrateFromExternalIdAsync(
            "wikidata",
            "wikidata",
            "Q2",
            "tv",
            "show",
            rootFolderId: null,
            monitoring: false,
            qualityTierListId: null,
            requestedViaWishlistId: null,
            tags: null,
            actingUserId: null).ConfigureAwait(false);

        // Assert
        Assert.That(result?.Id, Is.Not.Null.And.Not.EqualTo(existing.Id));
    }

    [Test]
    public async Task HydrateFromExternalIdAsync_ReturnsTheOriginalItem_WhenTheSameProviderAddsAgain()
    {
        // Arrange
        var provider = new Mock<IContentHierarchyMetadataProvider>();
        provider.SetupGet(item => item.ProviderType).Returns("tvmaze");
        provider.SetupGet(item => item.SupportedContentTypes).Returns(["tv"]);
        provider
            .Setup(item => item.TryGetMetadataAsync(It.IsAny<MetadataFetchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ContentHierarchyMetadataResult
            {
                Contribution = new MetadataContribution
                {
                    ProviderType = "tvmaze",
                    Title = "Firefly",
                    ExternalIds =
                    {
                        new ExternalId { Source = "tvmaze", Value = "180", Ordinal = 0 },
                        new ExternalId { Source = "imdb", Value = "tt0303461", Ordinal = 1 },
                    },
                },
            });
        var subject = new ContentService(
            _hierarchy,
            _content,
            _audit,
            Mock.Of<IRootFolderRepository>(),
            Mock.Of<IQualityTierListRepository>(),
            _metadata,
            [provider.Object],
            Mock.Of<IDownloadRepository>(),
            Mock.Of<IDownloadClientRepository>(),
            [],
            _transactions,
            _registry.Object,
            Mock.Of<IContentFileService>(),
            _time,
            NullLogger<ContentService>.Instance);
        var first = await subject.HydrateFromExternalIdAsync(
            "tvmaze",
            "tvmaze",
            "180",
            "tv",
            "show",
            rootFolderId: null,
            monitoring: false,
            qualityTierListId: null,
            requestedViaWishlistId: null,
            tags: null,
            actingUserId: null).ConfigureAwait(false);

        // Act
        var second = await subject.HydrateFromExternalIdAsync(
            "tvmaze",
            "tvmaze",
            "180",
            "tv",
            "show",
            rootFolderId: null,
            monitoring: false,
            qualityTierListId: null,
            requestedViaWishlistId: null,
            tags: null,
            actingUserId: null).ConfigureAwait(false);

        // Assert
        _context.ChangeTracker.Clear();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second?.Id, Is.EqualTo(first?.Id));
            Assert.That(await _context.ContentHierarchyItems.CountAsync().ConfigureAwait(false), Is.EqualTo(1));
        }
    }
}
