using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Content;
using Magpie.Abstractions.Releases;
using Magpie.Abstractions.Repositories;
using Magpie.Core;
using Magpie.Core.Jobs;
using Magpie.Core.Observability;
using Magpie.Core.Releases;
using Magpie.Data;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Paging;
using Magpie.Models.Releases;
using Magpie.Models.Storage;
using Magpie.Sdk.Content;
using Magpie.Sdk.Jobs;
using Magpie.Sdk.Releases;
using Magpie.Sdk.Services;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;
using NUnit.Framework.Constraints;

namespace Magpie.Test.Core.Jobs;

[TestFixture]
public sealed class DownloadImportItemJobTests
{
    private Mock<IDownloadRepository> _downloadRepository = null!;
    private Mock<IRootFolderRepository> _roots = null!;
    private Mock<IAuditRecordRepository> _auditRecords = null!;
    private Mock<IMediaFileRepository> _mediaFiles = null!;
    private Mock<IFileSystem> _fileSystem = null!;
    private Mock<IBlockedFileTypeRepository> _blocked = null!;
    private Mock<IContentFileService> _contentFiles = null!;
    private Mock<IContentTypeRegistry> _registry = null!;
    private Mock<IProgressReporter> _progress = null!;
    private Mock<IContentHierarchyItemRepository> _nodes = null!;
    private Mock<IDownloadScopeRepository> _scopes = null!;
    private Mock<IReleaseEvaluationService> _evaluation = null!;
    private Mock<IContentService> _content = null!;
    private Mock<ILogger<DownloadImportItemJob>> _logger = null!;
    private MagpieDbContext _dbContext = null!;
    private ITransactionManager _transactions = null!;
    private Download _download = null!;
    private Release _release = null!;
    private ContentHierarchyItem _node = null!;
    private MediaFile _priorFile = null!;
    private RootFolder _rootFolder = null!;
    private IJob _subject = null!;
    private JobContext _jobContext = null!;

    public static IEnumerable<TestCaseData> ScopedItemFiles()
    {
        yield return new TestCaseData(
            new[] { "/downloads/Release/Show.S01E01.mkv", "/downloads/Release/Show.S01E02.mkv" },
            Array.Empty<string>(),
            "No file matched content that needs it. Skipped 2 files: 2 outside the download scope. " +
            "Show.S01E01.mkv (Episode 1: outside the download scope); " +
            "Show.S01E02.mkv (Episode 2: outside the download scope)",
            Throws.InstanceOf<InvalidOperationException>());
        yield return new TestCaseData(
            new[] { "/downloads/Release/Show.S01E01.mkv", "/downloads/Release/Show.S01E03.mkv" },
            new[] { "Show.S01E03.mkv" },
            null,
            Throws.Nothing);
        yield return new TestCaseData(
            new[]
            {
                "/downloads/Release/Show.S01E01.mkv",
                "/downloads/Release/Show.S01E02.mkv",
                "/downloads/Release/Show.S01.Gag.Reel.mkv"
            },
            Array.Empty<string>(),
            "No file matched content that needs it. Skipped 3 files: 2 outside the download scope, " +
            "1 matches no single item. Show.S01E01.mkv (Episode 1: outside the download scope); " +
            "Show.S01E02.mkv (Episode 2: outside the download scope); " +
            "Show.S01.Gag.Reel.mkv (matches no single item)",
            Throws.InstanceOf<InvalidOperationException>());
        yield return new TestCaseData(
            new[] { "/downloads/Release/Show.S01.Gag.Reel.mkv", "/downloads/Release/Show.S01E03.mkv" },
            new[] { "Show.S01E03.mkv" },
            null,
            Throws.Nothing);
        yield return new TestCaseData(
            new[]
            {
                "/downloads/Release/Show.S01E01.mkv",
                "/downloads/Release/Show.S01E02.mkv",
                "/downloads/Release/RARBG.com.mkv"
            },
            Array.Empty<string>(),
            "No file matched content that needs it. Skipped 3 files: 2 outside the download scope, " +
            "1 matches no single item. Show.S01E01.mkv (Episode 1: outside the download scope); " +
            "Show.S01E02.mkv (Episode 2: outside the download scope); RARBG.com.mkv (matches no single item)",
            Throws.InstanceOf<InvalidOperationException>());
        yield return new TestCaseData(
            new[] { "/downloads/Release/Show.S01E03.mkv", "/downloads/Release/RARBG.com.mkv" },
            new[] { "Show.S01E03.mkv" },
            null,
            Throws.Nothing);
        yield return new TestCaseData(
            new[] { "/downloads/Release/01 - Chapter 1.mp3", "/downloads/Release/02 - Chapter 2.mp3" },
            new[] { "01 - Chapter 1.mp3", "02 - Chapter 2.mp3" },
            null,
            Throws.Nothing);
        yield return new TestCaseData(
            new[] { "/downloads/Release/The Martian - 01.mp3", "/downloads/Release/The Martian - 02.mp3" },
            new[] { "The Martian - 01.mp3", "The Martian - 02.mp3" },
            null,
            Throws.Nothing);
        yield return new TestCaseData(
            new[] { "/downloads/Release/Track 01.mp3", "/downloads/Release/Track 02.mp3" },
            new[] { "Track 01.mp3", "Track 02.mp3" },
            null,
            Throws.Nothing);
        yield return new TestCaseData(
            new[] { "/downloads/Release/a8f3k2j9x.mkv" },
            new[] { "a8f3k2j9x.mkv" },
            null,
            Throws.Nothing);
    }

    [SetUp]
    public void SetUp()
    {
        _downloadRepository = new Mock<IDownloadRepository> { CallBase = true };
        _dbContext = new MagpieDbContext(new DbContextOptionsBuilder<MagpieDbContext>()
            .UseSqlite("Data Source=:memory:").Options);
        _transactions = new TransactionManager(_dbContext, NullLogger<TransactionManager>.Instance);
        _auditRecords = new Mock<IAuditRecordRepository> { CallBase = true };
        _mediaFiles = new Mock<IMediaFileRepository> { CallBase = true };
        _fileSystem = new Mock<IFileSystem>();
        _fileSystem.Setup(files => files.GetFileIdentity(It.IsAny<string>())).Returns("owned-file");
        _fileSystem.Setup(files => files.GetFileVersion(It.IsAny<string>())).Returns("owned-version");
        _fileSystem.Setup(files => files.GetFileSize(It.Is<string>(path => Path.GetFileName(path) == "payload")))
            .Throws<FileNotFoundException>();
        _fileSystem.Setup(files => files.TransferToOwnedPathAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<ImportMode>(), It.IsAny<Func<string, Task>>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, ImportMode, Func<string, Task>, CancellationToken>(
                (_, _, _, created, _) => created("owned-file"));
        _fileSystem.Setup(files => files.TransferToOwnedPathAsync(It.IsAny<string>(), It.IsAny<string>(),
                ImportMode.Move, It.IsAny<Func<string, Task>>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, ImportMode, Func<string, Task>, CancellationToken>(
                async (source, _, _, created, _) =>
            {
                await created("owned-file").ConfigureAwait(false);
                _fileSystem.Setup(files => files.GetFileSize(source)).Throws<FileNotFoundException>();
            });
        _fileSystem.Setup(fileSystem => fileSystem.GetStorageCapacity(It.IsAny<string>()))
            .Returns(new StorageCapacity { VolumeId = "library", AvailableBytes = 1000 });
        _contentFiles = new Mock<IContentFileService>();
        _progress = new Mock<IProgressReporter>();
        _node = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ContentType = "type-a",
            Level = "leaf",
            Slug = "item",
            Name = "Item",
            EffectiveRootFolderId = Guid.NewGuid()
        };
        var contentItem = new ContentItem
        {
            Id = Guid.NewGuid(),
            ContentHierarchyItemId = _node.Id,
            Fulfillment = FulfillmentStatus.Upgradable
        };
        _release = new Release { Id = Guid.NewGuid(), Title = "Release", Protocol = "protocol-a" };
        _download = new Download
        {
            Id = new Guid("3d7b1e88-2a4c-4f51-9a6d-0b8e5c4f2a19"),
            Title = "Release",
            ExternalId = "external-id",
            Status = DownloadStatus.Downloaded,
            ReleaseId = _release.Id,
            OutputPath = "/downloads/new.mkv"
        };
        _downloadRepository.Setup(repository => repository.GetByIdAsync(
                _download.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_download);
        _downloadRepository.Setup(repository => repository.MarkImportingAsync(
                _download.Id, It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _downloadRepository.Setup(repository => repository.ListTransferAttemptsAsync(
                _download.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([_download]);
        var releases = new Mock<IReleaseRepository> { CallBase = true };
        releases.Setup(repository => repository.GetByIdAsync(_release.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_release);
        _nodes = new Mock<IContentHierarchyItemRepository> { CallBase = true };
        _nodes.Setup(repository => repository.GetLineageAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([_node]);
        _scopes = new Mock<IDownloadScopeRepository> { CallBase = true };
        _scopes.Setup(repository => repository.QueryAsync(
                It.IsAny<DownloadScopeQuery>(), It.IsAny<PagingParameter>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<DownloadScope>
            {
                Items = [new DownloadScope { DownloadId = _download.Id, ContentHierarchyItemId = _node.Id }]
            });
        _roots = new Mock<IRootFolderRepository> { CallBase = true };
        _rootFolder = new RootFolder
        {
            Name = "Library",
            Path = Path.GetFullPath("/library"),
            ContentType = "type-a",
            UpgradeFileHandling = UpgradeFileHandling.Replace
        };
        _roots.Setup(repository => repository.GetByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(_rootFolder);
        _content = new Mock<IContentService>();
        _content.Setup(service => service.GetOrCreateContentItemAsync(
                _node.Id, It.IsAny<DateTime>(), It.IsAny<Guid?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(contentItem);
        var contentRepository = new Mock<IContentRepository> { CallBase = true };
        contentRepository.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentItemQuery>(), It.IsAny<PagingParameter>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentItem>());
        var mappings = new Mock<IRemotePathMappingRepository> { CallBase = true };
        mappings.Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _blocked = new Mock<IBlockedFileTypeRepository> { CallBase = true };
        _blocked.Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(It.IsAny<string>())).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/new.mkv").FullName))
            .Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.MatchesAnyFileTypeAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/new.mkv"),
                Rename = new FileInfo("/library/new.mkv"),
                Item = _node
            });
        _evaluation = new Mock<IReleaseEvaluationService>();
        _evaluation.Setup(service => service.ResolveScopeAsync(
                _release, It.IsAny<IReadOnlyList<ContentFact>>(),
                _node.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseScopeResolution([], []));
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                _release,
                It.IsAny<ContentHierarchyItem>(),
                It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _priorFile = new MediaFile
        {
            Id = Guid.NewGuid(),
            ContentItemId = contentItem.Id,
            FilePath = "/library/old.mkv",
            FileKind = "Video"
        };
        _mediaFiles.Setup(repository => repository.QueryAsync(
                It.IsAny<MediaFileQuery>(), It.IsAny<PagingParameter>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<MediaFile> { Items = [_priorFile] });
        _registry = new Mock<IContentTypeRegistry>();
        _logger = new Mock<ILogger<DownloadImportItemJob>>();
        _subject = new DownloadImportItemJob(
            _auditRecords.Object,
            _downloadRepository.Object,
            _roots.Object,
            _nodes.Object,
            _mediaFiles.Object,
            releases.Object,
            Mock.Of<IReleaseScopeRepository>(),
            _scopes.Object,
            Mock.Of<IJobExecutionRepository>(),
            Mock.Of<IJobManager>(),
            _fileSystem.Object,
            _registry.Object,
            _contentFiles.Object,
            _blocked.Object,
            mappings.Object,
            Mock.Of<IDownloadClientRepository>(),
            Mock.Of<IRemotePathMappingService>(),
            _transactions,
            Mock.Of<IQualityService>(),
            contentRepository.Object,
            _content.Object,
            Mock.Of<ILibraryImportService>(),
            Mock.Of<IEventBus>(),
            _evaluation.Object,
            TimeProvider.System,
            _logger.Object,
            _progress.Object);

        _jobContext = new JobContext(
            ExecutionId: Guid.NewGuid(),
            ScheduleTriggerId: null,
            EventTriggerId: Guid.NewGuid(),
            ManualTriggerUserId: null,
            ExecutionMode: JobExecutionMode.Queue,
            Parameters: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["downloadId"] = "3d7b1e88-2a4c-4f51-9a6d-0b8e5c4f2a19"
            },
            Event: null);
    }

    [TearDown]
    public void TearDown()
    {
        _dbContext.Dispose();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExecuteAsync_SharesOneImportedFile_WhenUnrelatedItemsMatchTheRelease(bool reverseScopes)
    {
        // Arrange
        _node.CreatedAt = new DateTime(2020, 1, 1);
        var other = _node with
        {
            Id = Guid.NewGuid(),
            Slug = "other",
            CreatedAt = new DateTime(2021, 1, 1),
            EffectiveRootFolderId = Guid.NewGuid()
        };
        var otherContent = new ContentItem
        {
            Id = Guid.NewGuid(),
            ContentHierarchyItemId = other.Id,
            Fulfillment = FulfillmentStatus.Missing
        };
        _nodes.Setup(repository => repository.GetLineageAsync(other.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([other]);
        _roots.Setup(repository => repository.GetByIdAsync(other.EffectiveRootFolderId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RootFolder?)null);
        _content.Setup(service => service.GetOrCreateContentItemAsync(
                other.Id, It.IsAny<DateTime>(), It.IsAny<Guid?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(otherContent);
        DownloadScope[] scopes =
        [
            new() { DownloadId = _download.Id, ContentHierarchyItemId = _node.Id },
            new() { DownloadId = _download.Id, ContentHierarchyItemId = other.Id }
        ];
        _scopes.Setup(repository => repository.QueryAsync(
                It.IsAny<DownloadScopeQuery>(), It.IsAny<PagingParameter>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<DownloadScope> { Items = reverseScopes ? [.. scopes.Reverse()] : scopes });
        var matcher = new Mock<IReleaseMatchContentTypeDefinitionProvider>();
        matcher.Setup(provider => provider.IsMatch(
                It.IsAny<ContentTarget>(), It.IsAny<IReadOnlyList<IReadOnlyList<ContentFact>>>(),
                It.IsAny<Release>(), It.IsAny<IReadOnlyList<ContentFact>>()))
            .Returns(ReleaseMatchResult.Confident);
        _registry.Setup(registry => registry.FindProviderFor("type-a")).Returns(matcher.Object);
        var metadata = new Mock<IMaterializedMetadataRepository>();
        metadata.Setup(repository => repository.QueryAsync(
                It.IsAny<MetadataCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<MaterializedMetadata>());
        var evaluation = new ReleaseEvaluationService(
            _nodes.Object,
            metadata.Object,
            Mock.Of<IReleaseRepository>(),
            _downloadRepository.Object,
            Mock.Of<IQualityTierListRepository>(),
            _registry.Object,
            [],
            TimeProvider.System,
            _fileSystem.Object,
            NullLogger<ReleaseEvaluationService>.Instance);
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                _release, It.IsAny<ContentHierarchyItem>(), It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(), It.IsAny<CancellationToken>()))
            .Returns<Release, ContentHierarchyItem, IReadOnlyList<ContentHierarchyItem>,
                IReadOnlyList<ReleaseFileRef>, CancellationToken>(evaluation.AssignFilesToLeavesAsync);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.Verify(files => files.TransferToOwnedPathAsync(
                "/downloads/new.mkv", It.IsAny<string>(), ImportMode.Move,
                It.IsAny<Func<string, Task>>(), It.IsAny<CancellationToken>()), Times.Once);
            _contentFiles.Verify(service => service.PreviewRenameAsync(
                other.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()), Times.Never);
            _mediaFiles.Verify(repository => repository.CreateAsync(
                It.Is<MediaFile>(file => file.ContentItemId == _priorFile.ContentItemId &&
                    file.Coverage.Count == 1 && file.Coverage.Single().ContentItemId == otherContent.Id),
                null, It.IsAny<CancellationToken>()), Times.Once);
            _mediaFiles.Verify(repository => repository.CreateAsync(
                It.IsAny<MediaFile>(), null, It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.MarkImportedAsync(
                _download.Id, _node.Id, 1, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null,
                It.IsAny<CancellationToken>()), Times.Once);
            _scopes.Verify(repository => repository.DeleteAsync(
                It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
            _content.Verify(service => service.MaterializeFulfillmentStatusAsync(
                other.Id, null, false, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_KeepsSharedFile_WhenItsOwnerImportsAnUpgrade()
    {
        // Arrange
        _priorFile.Coverage.Add(new() { ContentItemId = Guid.NewGuid() });
        _mediaFiles.Setup(repository => repository.GetByIdAsync(_priorFile.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_priorFile);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.Verify(files => files.DeleteFile("/library/old.mkv"), Times.Never);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [TestCase("library")]
    [TestCase(null)]
    public async Task ExecuteAsync_HoldsBeforeTransfer_WhenCombinedFilesExceedAvailableCapacity(string? volumeId)
    {
        // Arrange
        _release.Protocol = "torrent";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/first.mkv", "/downloads/second.mkv"]);
        _fileSystem.Setup(fileSystem => fileSystem.GetFileSize(It.IsAny<string>())).Returns(100);
        _fileSystem.Setup(fileSystem => fileSystem.GetStorageCapacity(It.IsAny<string>()))
            .Returns(new StorageCapacity { VolumeId = volumeId, AvailableBytes = 150 });
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/first.mkv").FullName))
            .Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/second.mkv").FullName))
            .Returns(false);
        _contentFiles.Setup(service => service.PreviewRenameAsync(_node.Id,
                It.Is<FileInfo>(file => file.Name == "first.mkv"),
                It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/first.mkv"),
                Rename = new FileInfo("/library/first.mkv"),
                Item = _node
            });
        _contentFiles.Setup(service => service.PreviewRenameAsync(_node.Id,
                It.Is<FileInfo>(file => file.Name == "second.mkv"),
                It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/second.mkv"),
                Rename = new FileInfo("/library/second.mkv"),
                Item = _node
            });

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        _downloadRepository.Verify(repository => repository.SetImportCapacityReasonAsync(_download.Id,
            "Waiting for destination capacity: insufficient free space. Required: 200 bytes. Available: 150 bytes.",
            It.IsAny<DateTime>(), null, It.IsAny<CancellationToken>()), Times.Once);
        _fileSystem.Verify(fileSystem => fileSystem.Copy(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [TestCase(".mkv", null)]
    [TestCase("mkv", null)]
    [TestCase("*.mkv", null)]
    [TestCase("video/x-matroska", "video/x-matroska")]
    [TestCase("application/epub+zip", "application/epub+zip")]
    public void ExecuteAsync_FailsTheDownload_WhenFileMatchesDenyListPattern(string pattern, string? mimeType)
    {
        // Arrange
        _blocked.Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BlockedFileType { Pattern = pattern }]);
        _fileSystem.Setup(fileSystem => fileSystem.LookupMimeTypeAsync(
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(mimeType);

        // Act
        var error = Assert.CatchAsync(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Message, Does.Contain("contains a blocked file type"));
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.BlockedFileType,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_ImportsTheFile_WhenDenyListPatternIsMimeWildcard()
    {
        // Arrange
        _blocked.Setup(repository => repository.ListAllAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BlockedFileType { Pattern = "video/*" }]);
        _fileSystem.Setup(fileSystem => fileSystem.LookupMimeTypeAsync(
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("video/x-matroska");

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        _downloadRepository.Verify(repository => repository.MarkFailedAsync(
            It.IsAny<Guid>(),
            It.IsAny<DownloadStatus>(),
            DownloadFailureReason.BlockedFileType,
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<DateTime>(),
            It.IsAny<Guid?>(),
            It.IsAny<Guid?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ExecuteAsync_KeepsExistingFile_WhenOmittedPolicyResolvesToSkip(bool recovering)
    {
        // Arrange
        _rootFolder.DefaultImportCollisionMode = recovering ? ImportCollisionMode.Fail : ImportCollisionMode.Skip;
        _download.Status = recovering ? DownloadStatus.Importing : DownloadStatus.Downloaded;
        _download.ImportCollisionMode = recovering ? ImportCollisionMode.Skip : null;
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/new.mkv").FullName)).Returns(true);

        // Act
        var error = Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Message, Does.Contain("every planned operation collided under Skip collision mode"));
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.NoUsableContent,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.Move(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile(It.IsAny<string>()), Times.Never);
            _mediaFiles.Verify(repository => repository.CreateAsync(It.IsAny<MediaFile>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Never);
            _downloadRepository.Verify(repository => repository.MarkImportedAsync(
                _download.Id, It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_DoesNotLogTheStagingDirectory_WhenItIsAlreadyGone()
    {
        // Arrange
        _fileSystem.Setup(fileSystem => fileSystem.DeleteEmptyDirectory(It.IsAny<string>()))
            .Throws<DirectoryNotFoundException>();

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        _logger.Verify(
            logger => logger.Log(
                It.IsAny<LogLevel>(),
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsNotNull<DirectoryNotFoundException>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Never);
    }

    [Test]
    public async Task ExecuteAsync_DoesNotRepeatFileOperations_WhenRecoveredImportIsReplayed()
    {
        // Arrange
        _download.Status = DownloadStatus.Importing;
        _download.ImportCollisionMode = ImportCollisionMode.Replace;
        _downloadRepository.Setup(repository => repository.MarkImportedAsync(
                _download.Id, It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid?, int, DateTime, DateTime, Guid?, CancellationToken>((_, _, _, _, _, _, _) =>
                _download.Status = DownloadStatus.Imported).Returns(Task.CompletedTask);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.Verify(fileSystem => fileSystem.Move(It.IsAny<string>(),
                It.Is<string>(path => path.Replace('\\', '/').EndsWith("/library/new.mkv", StringComparison.Ordinal))),
                Times.Once);
            _mediaFiles.Verify(repository => repository.CreateAsync(It.IsAny<MediaFile>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Once);
        }
    }

    [TestCase("fail", ImportCollisionMode.Fail)]
    [TestCase("skip", ImportCollisionMode.Skip)]
    [TestCase("replace", ImportCollisionMode.Replace)]
    public async Task ExecuteAsync_StoresExplicitPolicyBeforeFileOperations_WhenImportStarts(
        string parameter, ImportCollisionMode mode)
    {
        // Arrange
        _jobContext = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["collisionMode"] = parameter }
        };
        _downloadRepository.Setup(repository => repository.MarkImportingAsync(_download.Id,
                It.IsAny<DateTime>(), It.IsAny<Guid?>(), mode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.MarkImportingAsync(_download.Id,
                It.IsAny<DateTime>(), It.IsAny<Guid?>(), mode, It.IsAny<CancellationToken>()), Times.Once);
            _fileSystem.VerifyNoOtherCalls();
            _mediaFiles.VerifyNoOtherCalls();
        }
    }

    [Test]
    public async Task ExecuteAsync_StoresRecoveryPolicyBeforeFileOperations_WhenResumingAnOldImport()
    {
        // Arrange
        _download.Status = DownloadStatus.Importing;
        _jobContext = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["collisionMode"] = "replace" }
        };
        _downloadRepository.Setup(repository => repository.SetImportCollisionModeAsync(_download.Id,
            ImportCollisionMode.Replace, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.SetImportCollisionModeAsync(_download.Id,
                ImportCollisionMode.Replace, It.IsAny<CancellationToken>()), Times.Once);
            _fileSystem.VerifyNoOtherCalls();
            _mediaFiles.VerifyNoOtherCalls();
        }
    }

    [TestCase(null, "owned-version", "File recovery could not read the destination file identity.")]
    [TestCase(
        "different-file",
        "owned-version",
        "The destination file no longer matches its recorded identity or version.")]
    [TestCase(
        "owned-file",
        "changed-version",
        "The destination file no longer matches its recorded identity or version.")]
    public void ExecuteAsync_FailsWithoutDeletingFiles_WhenRecoveryCannotVerifyDestination(
        string? identity,
        string version,
        string reason)
    {
        // Arrange
        _download.Status = DownloadStatus.Importing;
        _download.ImportRecoveryState = """
            {"Files":[{"Source":"/downloads/new.mkv","Destination":"/library/new.mkv","Mode":1,
            "Size":100,"Identity":"owned-file","SourceIdentity":"source-file",
            "SourceVersion":"owned-version","PublishedVersion":"owned-version"}],"Backups":[]}
            """;
        _fileSystem.Setup(files => files.GetFileSize(It.IsAny<string>())).Returns(100);
        _fileSystem.Setup(files => files.GetFileIdentity("/library/new.mkv")).Returns(identity);
        _fileSystem.Setup(files => files.GetFileIdentity("/downloads/new.mkv")).Returns("source-file");
        _fileSystem.Setup(files => files.GetFileVersion("/library/new.mkv")).Returns(version);
        using var source = new MemoryStream(new byte[100]);
        using var destination = new MemoryStream(new byte[100]);
        destination.WriteByte(1);
        destination.Position = 0;
        _fileSystem.Setup(files => files.OpenRead("/downloads/new.mkv")).Returns(source);
        _fileSystem.Setup(files => files.OpenRead("/library/new.mkv")).Returns(destination);

        // Act
        var error = Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Message, Does.Contain(reason));
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.ImportFailed,
                It.Is<string>(message => message.Contains(reason)),
                "ImportFailed",
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.SetImportRecoveryStateAsync(
                _download.Id,
                null,
                It.IsAny<string?>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Never);
            _fileSystem.Verify(files => files.DeleteFile(It.IsAny<string>()), Times.Never);
            _fileSystem.Verify(files => files.Move(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<bool>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_RecoversOwnedCopy_WhenOnlyItsRecordedVersionChanged()
    {
        // Arrange
        _download.Status = DownloadStatus.Importing;
        _download.ImportRecoveryState = """
            {"Files":[{"Source":"/downloads/new.mkv","Destination":"/library/new.mkv","Mode":1,
            "Size":100,"Identity":"owned-file","SourceIdentity":"source-file",
            "SourceVersion":"owned-version","PublishedVersion":"owned-version"}],"Backups":[]}
            """;
        _fileSystem.Setup(files => files.GetFileSize(It.IsAny<string>())).Returns(100);
        _fileSystem.Setup(files => files.GetFileIdentity("/downloads/new.mkv")).Returns("source-file");
        var destinationPath = Path.GetFullPath("/library/new.mkv");
        var destinationVersion = "changed-version";
        _fileSystem.Setup(files => files.GetFileVersion(
                It.Is<string>(path => Path.GetFullPath(path) == destinationPath)))
            .Returns(() => destinationVersion);
        _fileSystem.Setup(files => files.Move(It.IsAny<string>(), destinationPath, It.IsAny<bool>()))
            .Callback(() => destinationVersion = "owned-version");
        using var source = new MemoryStream(new byte[100]);
        using var destination = new MemoryStream(new byte[100]);
        _fileSystem.Setup(files => files.OpenRead("/downloads/new.mkv")).Returns(source);
        _fileSystem.Setup(files => files.OpenRead("/library/new.mkv")).Returns(destination);
        _downloadRepository.Setup(repository => repository.SetImportRecoveryStateAsync(
                _download.Id,
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string?, string?, DateTime, Guid?, CancellationToken>((_, state, _, _, _, _) =>
                _download.ImportRecoveryState = state);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_download.ImportRecoveryState, Is.Null);
            _fileSystem.Verify(files => files.DeleteFile("/library/new.mkv"), Times.Once);
            _fileSystem.Verify(files => files.DeleteFile("/downloads/new.mkv"), Times.Never);
        }
    }

    [TestCase(true, "Rollback outcome: reverted. Reverted 1 of 1")]
    [TestCase(false, "Rollback outcome: partially-reverted. Reverted 0 of 1")]
    public void ExecuteAsync_ReportsStagedRecovery_WhenThePublishedVersionCheckpointFails(
        bool restoreSucceeds,
        string outcome)
    {
        // Arrange
        if (!restoreSucceeds)
        {
            _fileSystem.Setup(files => files.Move(
                It.Is<string>(path => Path.GetFileName(path) == "payload"),
                "/downloads/new.mkv",
                It.IsAny<bool>())).Throws<IOException>();
        }

        _fileSystem.Setup(files => files.GetFileSize(It.Is<string>(path => Path.GetFileName(path) == "payload")))
            .Returns(0);
        _fileSystem.Setup(files => files.GetFileSize(new FileInfo("/library/new.mkv").FullName))
            .Throws<FileNotFoundException>();
        _downloadRepository.SetupSequence(repository => repository.SetImportRecoveryStateAsync(
                _download.Id,
                It.Is<string?>(state => state != null &&
                    state.Contains("\"PublishedVersion\":\"owned-version\"")),
                null,
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Checkpoint failed."))
            .Returns(Task.CompletedTask);

        // Act
        var exception = Assert.ThrowsAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception!.Message, Does.Contain("could not store file recovery state"));
            Assert.That(exception.Message, Does.Contain(outcome));
            if (!restoreSucceeds)
            {
                Assert.That(exception.Message, Does.Contain("File recovery could not restore a transferred file."));
            }

            _fileSystem.Verify(files => files.Move(
                It.Is<string>(path => Path.GetFileName(path) == "payload"),
                "/downloads/new.mkv",
                It.IsAny<bool>()), Times.Once);
        }
    }

    [Test]
    public void ExecuteAsync_FailsWithRetainedRecovery_WhenAllRecordedFilesAreMissing()
    {
        // Arrange
        _download.Status = DownloadStatus.Importing;
        _download.ImportRecoveryState = """
            {"Files":[{"Source":"/downloads/new.mkv","Destination":"/library/new.mkv","Mode":1,
            "Size":100,"Identity":"owned-file","SourceIdentity":"source-file",
            "SourceVersion":"owned-version","PublishedVersion":"owned-version"}],"Backups":[]}
            """;
        _fileSystem.Setup(files => files.GetFileSize(It.IsAny<string>())).Throws<FileNotFoundException>();

        // Act
        var error = Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.Message, Does.Contain("The import source and transferred files are missing."));
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.ImportFailed,
                It.Is<string>(message => message.Contains("The import source and transferred files are missing.")),
                "ImportFailed",
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.SetImportRecoveryStateAsync(
                _download.Id,
                null,
                It.IsAny<string?>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public void Spec_DoesNotPopulateCollisionDefault_WhenPolicyShouldBeInherited()
    {
        // Arrange
        var parameter = DownloadImportItemJob.Spec.Parameters.Single(parameter => parameter.Name == "collisionMode");

        // Act
        var value = parameter.DefaultValue;

        // Assert
        Assert.That(value, Is.Null);
    }

    [Test]
    public async Task ExecuteAsync_DoesNotStartASecondImport_WhenTheDownloadIsAlreadyImported()
    {
        // Arrange
        _downloadRepository
            .Setup(repository => repository.GetByIdAsync(
                new Guid("3d7b1e88-2a4c-4f51-9a6d-0b8e5c4f2a19"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Download
            {
                Id = new Guid("3d7b1e88-2a4c-4f51-9a6d-0b8e5c4f2a19"),
                Status = DownloadStatus.Imported,
                Title = "Some release",
                ExternalId = "abc",
                DownloadClientId = Guid.NewGuid(),
                CreatedAt = new DateTime(2026, 7, 17, 12, 0, 0, DateTimeKind.Utc)
            });

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(
                repository => repository.GetByIdAsync(
                    new Guid("3d7b1e88-2a4c-4f51-9a6d-0b8e5c4f2a19"),
                    It.IsAny<CancellationToken>()),
                Times.Once);
            _downloadRepository.Verify(
                repository => repository.MarkImportingAsync(
                    It.IsAny<Guid>(),
                    It.IsAny<DateTime>(),
                    It.IsAny<Guid?>(),
                    It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_LeavesFilesUntouched_WhenCancellationWinsTheImportTransition()
    {
        // Arrange
        _downloadRepository.Setup(repository => repository.MarkImportingAsync(
                _download.Id, It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.VerifyNoOtherCalls();
            _mediaFiles.VerifyNoOtherCalls();
            _contentFiles.VerifyNoOtherCalls();
            _auditRecords.VerifyNoOtherCalls();
            _progress.Verify(progress => progress.Report(
                1, "The download status changed before import could start."), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_LeavesFilesUntouchedWithoutFailure_WhenCompletedLoserWasCancelled()
    {
        // Arrange
        _download.Status = DownloadStatus.Cancelled;

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.VerifyNoOtherCalls();
            _mediaFiles.VerifyNoOtherCalls();
            _contentFiles.VerifyNoOtherCalls();
            _auditRecords.VerifyNoOtherCalls();
            _downloadRepository.Verify(repository => repository.MarkImportingAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
            _progress.Verify(progress => progress.Report(
                1, "The download was cancelled. No files were imported."), Times.Once);
        }
    }

    [Test]
    public void ExecuteAsync_ReportsPartialRollback_WhenCancellationRecoveryCannotRestoreTransferredFile()
    {
        // Arrange
        using var cancellation = new CancellationTokenSource();
        var activities = new List<Activity>();
        using var trace = new Activity("test").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DownloadTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace.TraceId)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/a.mkv", "/downloads/b.mkv"]);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/a.mkv").FullName))
            .Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/b.mkv").FullName))
            .Returns(false);
        _contentFiles.SetupSequence(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/a.mkv"),
                Rename = new FileInfo("/library/a.mkv"),
                Item = _node
            })
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/b.mkv"),
                Rename = new FileInfo("/library/b.mkv"),
                Item = _node
            });
        _fileSystem.Setup(fileSystem => fileSystem.Move(
                It.IsAny<string>(),
                new FileInfo("/library/a.mkv").FullName,
                false))
            .Callback(cancellation.Cancel);
        _fileSystem.Setup(fileSystem => fileSystem.Move(
                new FileInfo("/library/a.mkv").FullName,
                "/downloads/a.mkv",
                false))
            .Throws(new IOException("The source directory is read-only."));

        // Act
        var error = Assert.CatchAsync<OperationCanceledException>(
            () => _subject.ExecuteAsync(_jobContext, cancellation.Token));

        // Assert
        var transfer = activities.Single(activity => activity.OperationName == "Transfer");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.CancellationToken, Is.EqualTo(cancellation.Token));
            Assert.That(
                transfer.GetTagItem("magpie.import.outcome"),
                Is.EqualTo("partially-reverted"));
            _fileSystem.Verify(fileSystem => fileSystem.Move(
                new FileInfo("/library/a.mkv").FullName,
                "/downloads/a.mkv",
                false), Times.Once);
        }
    }

    [Test]
    public void ExecuteAsync_ReportsCompleteRollback_WhenTransferFailsAfterOneFile()
    {
        // Arrange
        var activities = new List<Activity>();
        using var trace = new Activity("test").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DownloadTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace.TraceId)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/a.mkv", "/downloads/b.mkv"]);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/a.mkv").FullName))
            .Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/b.mkv").FullName))
            .Returns(false);
        _contentFiles.SetupSequence(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/a.mkv"),
                Rename = new FileInfo("/library/a.mkv"),
                Item = _node
            })
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/b.mkv"),
                Rename = new FileInfo("/library/b.mkv"),
                Item = _node
            });
        var original = new IOException("The destination is unavailable.");
        _fileSystem.Setup(fileSystem => fileSystem.TransferToOwnedPathAsync("/downloads/b.mkv", It.IsAny<string>(),
                ImportMode.Move, It.IsAny<Func<string, Task>>(), It.IsAny<CancellationToken>()))
            .Throws(original);
        _fileSystem.Setup(files => files.GetFileSize(new FileInfo("/library/b.mkv").FullName))
            .Throws<FileNotFoundException>();

        // Act
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        var transfer = activities.Single(activity => activity.OperationName == "Transfer");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.InnerException, Is.SameAs(original));
            Assert.That(error.Message, Does.Contain("Rollback outcome: reverted."));
            Assert.That(error.Message, Does.Contain("Reverted 1 of 1 transferred file(s)"));
            Assert.That(transfer.Status, Is.EqualTo(ActivityStatusCode.Error));
            Assert.That(transfer.StatusDescription, Is.EqualTo("The destination is unavailable."));
            Assert.That(transfer.GetTagItem("error.type"), Is.EqualTo("System.IO.IOException"));
            Assert.That(transfer.GetTagItem("magpie.import.outcome"), Is.EqualTo("reverted"));
            Assert.That(transfer.GetTagItem("magpie.import.rollback_transfer_count"), Is.EqualTo(1));
            Assert.That(transfer.GetTagItem("magpie.import.rollback_reverted_transfer_count"), Is.EqualTo(1));
            _fileSystem.Verify(fileSystem => fileSystem.Move(
                new FileInfo("/library/a.mkv").FullName,
                "/downloads/a.mkv",
                false), Times.Once);
        }
    }

    [Test]
    public void ExecuteAsync_ReportsPartialRollback_WhenCopiedFileCannotBeDeleted()
    {
        // Arrange
        _release.Protocol = "torrent";
        _fileSystem.Setup(files => files.GetFileIdentity("/downloads/a.mkv")).Returns("source-a");
        _fileSystem.Setup(files => files.GetFileIdentity("/downloads/b.mkv")).Returns("source-b");
        var activities = new List<Activity>();
        using var trace = new Activity("test").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DownloadTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace.TraceId)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/a.mkv", "/downloads/b.mkv"]);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/a.mkv").FullName))
            .Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/b.mkv").FullName))
            .Returns(false);
        _contentFiles.SetupSequence(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/a.mkv"),
                Rename = new FileInfo("/library/a.mkv"),
                Item = _node
            })
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/b.mkv"),
                Rename = new FileInfo("/library/b.mkv"),
                Item = _node
            });
        var original = new IOException("The destination is unavailable.");
        _fileSystem.Setup(fileSystem => fileSystem.TransferToOwnedPathAsync("/downloads/b.mkv", It.IsAny<string>(),
                ImportMode.Copy, It.IsAny<Func<string, Task>>(), It.IsAny<CancellationToken>()))
            .Throws(original);
        _fileSystem.Setup(files => files.GetFileSize(new FileInfo("/library/b.mkv").FullName))
            .Throws<FileNotFoundException>();
        _fileSystem.Setup(fileSystem => fileSystem.DeleteFile(new FileInfo("/library/a.mkv").FullName))
            .Throws(new IOException("The copied file is read-only."));

        // Act
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        var transfer = activities.Single(activity => activity.OperationName == "Transfer");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.InnerException, Is.SameAs(original));
            Assert.That(error.Message, Does.Contain("Rollback outcome: partially-reverted."));
            Assert.That(transfer.GetTagItem("magpie.import.outcome"), Is.EqualTo("partially-reverted"));
            Assert.That(transfer.GetTagItem("magpie.import.rollback_transfer_count"), Is.EqualTo(1));
            Assert.That(transfer.GetTagItem("magpie.import.rollback_reverted_transfer_count"), Is.EqualTo(0));
            _fileSystem.Verify(fileSystem => fileSystem.TransferToOwnedPathAsync("/downloads/a.mkv",
                It.IsAny<string>(), ImportMode.Copy, It.IsAny<Func<string, Task>>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile(
                new FileInfo("/library/a.mkv").FullName), Times.Once);
        }
    }

    [Test]
    public void ExecuteAsync_AttemptsEveryRollback_WhenMultipleTransferredFilesCannotBeRestored()
    {
        // Arrange
        var activities = new List<Activity>();
        using var trace = new Activity("test").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DownloadTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace.TraceId)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/a.mkv", "/downloads/b.mkv", "/downloads/c.mkv"]);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(It.Is<string>(path =>
                path.EndsWith("a.mkv", StringComparison.Ordinal) ||
                path.EndsWith("b.mkv", StringComparison.Ordinal) ||
                path.EndsWith("c.mkv", StringComparison.Ordinal))))
            .Returns(false);
        _contentFiles.SetupSequence(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/a.mkv"),
                Rename = new FileInfo("/library/a.mkv"),
                Item = _node
            })
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/b.mkv"),
                Rename = new FileInfo("/library/b.mkv"),
                Item = _node
            })
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/c.mkv"),
                Rename = new FileInfo("/library/c.mkv"),
                Item = _node
            });
        var original = new IOException("The destination is unavailable.");
        _fileSystem.Setup(fileSystem => fileSystem.TransferToOwnedPathAsync("/downloads/c.mkv", It.IsAny<string>(),
                ImportMode.Move, It.IsAny<Func<string, Task>>(), It.IsAny<CancellationToken>()))
            .Throws(original);
        _fileSystem.Setup(files => files.GetFileSize(new FileInfo("/library/c.mkv").FullName))
            .Throws<FileNotFoundException>();
        _fileSystem.Setup(fileSystem => fileSystem.Move(
                new FileInfo("/library/a.mkv").FullName,
                "/downloads/a.mkv",
                false))
            .Throws(new IOException("The first source directory is read-only."));
        _fileSystem.Setup(fileSystem => fileSystem.Move(
                new FileInfo("/library/b.mkv").FullName,
                "/downloads/b.mkv",
                false))
            .Throws(new IOException("The second source directory is read-only."));

        // Act
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        var transfer = activities.Single(activity => activity.OperationName == "Transfer");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.InnerException, Is.SameAs(original));
            Assert.That(error.Message, Does.Contain("Rollback outcome: partially-reverted."));
            Assert.That(error.Message, Does.Contain("Reverted 0 of 2 transferred file(s)"));
            Assert.That(transfer.GetTagItem("magpie.import.outcome"), Is.EqualTo("partially-reverted"));
            _fileSystem.Verify(fileSystem => fileSystem.Move(
                new FileInfo("/library/a.mkv").FullName,
                "/downloads/a.mkv",
                false), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.Move(
                new FileInfo("/library/b.mkv").FullName,
                "/downloads/b.mkv",
                false), Times.Once);
        }
    }

    [TestCase("Import")]
    [TestCase("ImportUpgradable")]
    public void ExecuteAsync_PreservesSupersededFile_WhenImportAuditFails(string operation)
    {
        // Arrange
        var destination = new FileInfo("/library/new.mkv").FullName;
        _fileSystem.Setup(fileSystem => fileSystem.Move(
                It.Is<string>(path => Path.GetFileName(path) == "payload"), destination, false))
            .Callback(() =>
            {
                _fileSystem.Setup(fileSystem => fileSystem.FileExists("/downloads/new.mkv")).Returns(false);
                _fileSystem.Setup(fileSystem => fileSystem.FileExists(destination)).Returns(true);
            });
        _auditRecords.Setup(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == operation), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The audit write failed."));

        // Act
        var exception = Assert.ThrowsAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Is.EqualTo("The audit write failed."));
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Never);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Never);
            _fileSystem.Verify(fileSystem => fileSystem.Move(
                It.Is<string>(path => path.Replace('\\', '/').EndsWith("/library/new.mkv", StringComparison.Ordinal)),
                "/downloads/new.mkv"), Times.Once);
        }
    }

    [Test]
    public void ExecuteAsync_PreservesPersistenceFailure_WhenReplaceBackupCannotBeRestored()
    {
        // Arrange
        var activities = new List<Activity>();
        using var trace = new Activity("test").Start();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == DownloadTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.TraceId == trace.TraceId)
                {
                    activities.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        _jobContext = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["collisionMode"] = "replace" }
        };
        _downloadRepository.Setup(repository => repository.MarkImportingAsync(
                _download.Id,
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                ImportCollisionMode.Replace,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var destination = new FileInfo("/library/new.mkv").FullName;
        var backup = $"{destination}.magpie-replace-{_download.Id:N}.orig";
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(destination)).Returns(true);
        var original = new InvalidOperationException("The audit write failed.");
        _auditRecords.Setup(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation.StartsWith("Import", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(original);
        _fileSystem.Setup(fileSystem => fileSystem.Move(backup, destination, false))
            .Throws(new IOException("The backup volume is unavailable."));
        _fileSystem.Setup(fileSystem => fileSystem.Move(
                It.Is<string>(path => Path.GetFileName(path) == "payload"), destination, false))
            .Callback(() => _fileSystem.Setup(fileSystem => fileSystem.FileExists("/downloads/new.mkv"))
                .Returns(false));
        _fileSystem.Setup(fileSystem => fileSystem.Move(destination, "/downloads/new.mkv", false))
            .Callback(() => _fileSystem.Setup(fileSystem => fileSystem.GetFileSize(destination))
                .Throws<FileNotFoundException>());

        // Act
        var error = Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        var import = activities.Single(activity => activity.OperationName == "DownloadImport");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error!.InnerException, Is.SameAs(original));
            Assert.That(import.GetTagItem("magpie.import.rollback_outcome"), Is.EqualTo("partially-reverted"));
            Assert.That(import.GetTagItem("magpie.import.rollback_transfer_count"), Is.EqualTo(1));
            Assert.That(import.GetTagItem("magpie.import.rollback_reverted_transfer_count"), Is.EqualTo(1));
            Assert.That(import.GetTagItem("magpie.import.rollback_replace_backup_count"), Is.EqualTo(1));
            Assert.That(import.GetTagItem("magpie.import.rollback_restored_replace_backup_count"), Is.EqualTo(0));
            _fileSystem.Verify(fileSystem => fileSystem.Move(destination, "/downloads/new.mkv", false), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.Move(backup, destination, false), Times.Once);
        }
    }

    [TestCase(MonitoringMode.Monitored)]
    [TestCase(MonitoringMode.Shotgun)]
    public async Task ExecuteAsync_DeletesSupersededFile_WhenOutermostTransactionCommits(MonitoringMode monitoring)
    {
        // Arrange
        _node.EffectiveMonitoring = monitoring;
        _mediaFiles.Setup(repository => repository.DeleteAsync(_priorFile.Id, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        await _transactions.ExecuteWithTransactionAsync(async token =>
        {
            await _subject.ExecuteAsync(_jobContext, token).ConfigureAwait(false);
        }).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Once);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Once);
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "SupersedeUpgrade" &&
                    record.EntityId == "3d7b1e88-2a4c-4f51-9a6d-0b8e5c4f2a19" &&
                    record.Detail == "Removed previous file /library/old.mkv (0) after importing a quality upgrade " +
                        "for Release."),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public void ExecuteAsync_PreservesSupersededFile_WhenOutermostTransactionRollsBack()
    {
        // Arrange
        // Act
        var exception = Assert.ThrowsAsync<InvalidOperationException>(() =>
            _transactions.ExecuteWithTransactionAsync(async token =>
            {
                await _subject.ExecuteAsync(_jobContext, token).ConfigureAwait(false);
                throw new InvalidOperationException("The outer transaction failed.");
            }));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.Message, Is.EqualTo("The outer transaction failed."));
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_WritesOneAuditRecordForThePlannedOperation_WhenDryRunIsRequested()
    {
        // Arrange
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record =>
                    record.Category == "Integrations" &&
                    record.Operation == "ImportDryRun" &&
                    record.EntityType == "Download" &&
                    record.EntityId == "3d7b1e88-2a4c-4f51-9a6d-0b8e5c4f2a19" &&
                    record.Detail!.StartsWith("Dry run: move /downloads/new.mkv -> ", StringComparison.Ordinal) &&
                    record.Detail!.Replace('\\', '/').EndsWith("/library/new.mkv", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()), Times.Once);
            _progress.Verify(progress => progress.Report(
                1, "Dry run: move 1 file(s). The audit history of the download holds the plan."), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.Move(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _fileSystem.Verify(fileSystem => fileSystem.Copy(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
            _mediaFiles.Verify(repository => repository.CreateAsync(
                It.IsAny<MediaFile>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
            _downloadRepository.Verify(repository => repository.MarkImportingAsync(
                It.IsAny<Guid>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [TestCase("x", 251)]
    [TestCase("界", 80)]
    public async Task ExecuteAsync_ReservesTheSidecarSuffix_WhenThePrimaryNameFillsAComponent(
        string character, int repeat)
    {
        // Arrange
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "leaf",
                    DisplayName = "Leaf",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"],
                    AcceptedSidecarTypes = [".srt"]
                }
            ]
        });
        _fileSystem.Setup(files => files.MatchesAnyFileTypeAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, IReadOnlyList<string>? types, CancellationToken _) =>
                types?.Any(type => path.EndsWith(type, StringComparison.OrdinalIgnoreCase)) == true);
        _fileSystem.Setup(files => files.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(files => files.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/Movie.mkv", "/downloads/Movie.en.forced.srt"]);
        var name = string.Concat(Enumerable.Repeat(character, repeat));
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/Movie.mkv"),
                Rename = new FileInfo(Path.Combine("/library", name + ".mkv")),
                Item = _node
            });
        var destinations = new List<string>();
        _auditRecords.Setup(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun"), It.IsAny<CancellationToken>()))
            .Callback<AuditRecord, CancellationToken>((record, _) =>
                destinations.Add(record.Detail![(record.Detail!.IndexOf(" -> ", StringComparison.Ordinal) + 4)..]))
            .ReturnsAsync((AuditRecord record, CancellationToken _) => record);
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(destinations, Has.Count.EqualTo(2));
            Assert.That(destinations.All(path => Encoding.UTF8.GetByteCount(Path.GetFileName(path)) <= 255), Is.True);
            var primary = destinations.Single(path => path.EndsWith(".mkv", StringComparison.Ordinal));
            var sidecar = destinations.Single(path => path.EndsWith(".srt", StringComparison.Ordinal));
            Assert.That(Path.GetFileName(sidecar),
                Is.EqualTo(Path.GetFileNameWithoutExtension(primary) + ".en.forced.srt"));
            _fileSystem.Verify(files => files.Move(It.IsAny<string>(), It.IsAny<string>(), false), Times.Never);
        }
    }

    [TestCase("Movie.en.srt", "Masked (1999).en.srt")]
    [TestCase("Movie.fr.srt", "Masked (1999).fr.srt")]
    [TestCase("Movie.en.forced.srt", "Masked (1999).en.forced.srt")]
    [TestCase("Movie.en.sdh.srt", "Masked (1999).en.sdh.srt")]
    [TestCase("Movie.en.cc.srt", "Masked (1999).en.cc.srt")]
    public async Task ExecuteAsync_KeepsSidecarSuffix_WhenMaskRenamesPrimary(string sidecar, string expectedName)
    {
        // Arrange
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "leaf",
                    DisplayName = "Leaf",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"],
                    AcceptedSidecarTypes = [".srt"]
                }
            ]
        });
        _fileSystem.Setup(fileSystem => fileSystem.MatchesAnyFileTypeAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, IReadOnlyList<string>? types, CancellationToken _) =>
                types?.Any(type => path.EndsWith(type, StringComparison.OrdinalIgnoreCase)) == true);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/Movie.mkv", $"/downloads/{sidecar}"]);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/Movie.mkv"),
                Rename = new FileInfo("/library/Masked (1999).mkv"),
                Item = _node
            });
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };
        var expected = new FileInfo($"/library/{expectedName}").FullName;

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                    record.Detail == $"Dry run: move /downloads/{sidecar} -> {expected}"),
                It.IsAny<CancellationToken>()), Times.Once());
            _contentFiles.Verify(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_KeepsSidecarSuffix_WhenAPathProviderNamesThePrimaryWithoutAMask()
    {
        // Arrange
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "leaf",
                    DisplayName = "Leaf",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"],
                    AcceptedSidecarTypes = [".srt"]
                }
            ]
        });
        _fileSystem.Setup(fileSystem => fileSystem.MatchesAnyFileTypeAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, IReadOnlyList<string>? types, CancellationToken _) =>
                types?.Any(type => path.EndsWith(type, StringComparison.OrdinalIgnoreCase)) == true);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/Show.S01E01.mkv", "/downloads/Show.S01E01.en.srt"]);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/Show.S01E01.mkv"),
                Rename = new FileInfo("/library/Show - S01E01 - Title.mkv"),
                Item = _node
            });
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };
        var expected = new FileInfo("/library/Show - S01E01 - Title.en.srt").FullName;

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        _auditRecords.Verify(repository => repository.CreateAsync(
            It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                record.Detail == $"Dry run: move /downloads/Show.S01E01.en.srt -> {expected}"),
            It.IsAny<CancellationToken>()), Times.Once());
    }

    [Test]
    public async Task ExecuteAsync_LeavesUnrelatedSubtitles_WhenOnlyAFlagOrLanguageLooksAlike()
    {
        // Arrange
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "leaf",
                    DisplayName = "Leaf",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"],
                    AcceptedSidecarTypes = [".srt"]
                }
            ]
        });
        _fileSystem.Setup(fileSystem => fileSystem.MatchesAnyFileTypeAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, IReadOnlyList<string>? types, CancellationToken _) =>
                types?.Any(type => path.EndsWith(type, StringComparison.OrdinalIgnoreCase)) == true);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(
            [
                "/downloads/Movie.mkv",
                "/downloads/Movie.en.forced.srt",
                "/downloads/Other.en.forced.srt",
                "/downloads/Movie.en.forcedx.srt",
                "/downloads/Movie Extras.en.sdh.srt"
            ]);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/Movie.mkv"),
                Rename = new FileInfo("/library/Masked (1999).mkv"),
                Item = _node
            });
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };
        var expected = new FileInfo("/library/Masked (1999).en.forced.srt").FullName;

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                    record.Detail == $"Dry run: move /downloads/Movie.en.forced.srt -> {expected}"),
                It.IsAny<CancellationToken>()), Times.Once());
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                    record.Detail!.StartsWith(
                        "Dry run: move /downloads/Other.en.forced.srt ",
                        StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()), Times.Never);
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                    record.Detail!.StartsWith(
                        "Dry run: move /downloads/Movie.en.forcedx.srt ",
                        StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()), Times.Never);
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                    record.Detail!.StartsWith(
                        "Dry run: move /downloads/Movie Extras.en.sdh.srt ",
                        StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_WritesOneAuditRecordForEachDestination_WhenDryRunPlansTwoFiles()
    {
        // Arrange
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/new.mkv")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/new.mkv"))
            .Returns(["/downloads/a.mkv", "/downloads/b.mkv"]);
        _contentFiles.SetupSequence(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/a.mkv"),
                Rename = new FileInfo("/library/new.mkv"),
                Item = _node
            })
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/b.mkv"),
                Rename = new FileInfo("/library/other.mkv"),
                Item = _node
            });
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                    record.Detail!.StartsWith("Dry run: move /downloads/a.mkv -> ", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()), Times.Once);
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                    record.Detail!.StartsWith("Dry run: move /downloads/b.mkv -> ", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()), Times.Once);
            _progress.Verify(progress => progress.Report(
                1, "Dry run: move 2 file(s). The audit history of the download holds the plan."), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_KeepsSupersededFileTracked_WhenSupersededFileCannotBeDeleted()
    {
        // Arrange
        _fileSystem.Setup(fileSystem => fileSystem.DeleteFile("/library/old.mkv"))
            .Throws(new IOException("The file is locked."));

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Never);
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "FileDeleteFailed" &&
                    record.EntityId == _priorFile.Id.ToString() &&
                    record.Detail == "Could not delete the superseded file /library/old.mkv."),
                It.IsAny<CancellationToken>()), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.Move(
                It.IsAny<string>(), "/downloads/new.mkv"), Times.Never);
            _downloadRepository.Verify(repository => repository.MarkImportedAsync(
                _download.Id, _node.Id, 1, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null,
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_KeepsExistingFile_WhenImportPlacesNoPrimaryFile()
    {
        // Arrange
        _rootFolder.DefaultImportCollisionMode = ImportCollisionMode.Skip;
        _download.OutputPath = "/downloads/Release";
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "leaf",
                    DisplayName = "Leaf",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"],
                    AcceptedSidecarTypes = [".srt"]
                }
            ]
        });
        _fileSystem.Setup(fileSystem => fileSystem.MatchesAnyFileTypeAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, IReadOnlyList<string>? types, CancellationToken _) =>
                types?.Any(type => path.EndsWith(type, StringComparison.OrdinalIgnoreCase)) == true);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(["/downloads/Release/new.mkv", "/downloads/Release/new.en.srt"]);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/new.mkv").FullName)).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/new.en.srt").FullName))
            .Returns(false);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.MarkImportedAsync(
                _download.Id, _node.Id, 1, It.IsAny<DateTime>(), It.IsAny<DateTime>(), null,
                It.IsAny<CancellationToken>()), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Never);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public void ExecuteAsync_FailsWithNoUsableContent_WhenOnlyExtrasRemainAndAnotherAttemptOfTheTransferImported()
    {
        // Arrange
        var imported = new Download
        {
            Id = new Guid("5c2e9a41-7b3d-4e68-a1f0-9d8c6b4e2f73"),
            Title = "Release",
            ExternalId = "external-id",
            Status = DownloadStatus.Imported,
            ReleaseId = _release.Id,
            OutputPath = "/downloads/Release"
        };
        _download.OutputPath = "/downloads/Release";
        _downloadRepository.Setup(repository => repository.ListTransferAttemptsAsync(
                _download.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([_download, imported]);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(["/downloads/Release/Featurettes/Making Of.mkv"]);

        // Act
        Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.NoUsableContent,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.PatchAsync(
                It.IsAny<DownloadPatch>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [TestCase(null)]
    [TestCase(FulfillmentStatus.Upgradable)]
    public void ExecuteAsync_FailsWithNoUsableContent_WhenThePackMissesAnEpisodeOfItsScope(
        FulfillmentStatus? missingFulfillment)
    {
        // Arrange
        _node.Level = "season";
        var packed = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = _node.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e01",
            Name = "Episode 1",
            EffectiveMonitoring = MonitoringMode.Monitored,
            EffectiveRootFolderId = _node.EffectiveRootFolderId,
            ContentItem = new ContentItem { Id = Guid.NewGuid(), Fulfillment = FulfillmentStatus.Fulfilled }
        };
        var missing = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = _node.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e02",
            Name = "Episode 2",
            EffectiveMonitoring = MonitoringMode.Monitored,
            EffectiveRootFolderId = _node.EffectiveRootFolderId,
            ContentItem = missingFulfillment is { } fulfillment
                ? new ContentItem { Id = Guid.NewGuid(), Fulfillment = fulfillment }
                : null
        };
        var imported = new Download
        {
            Id = new Guid("5c2e9a41-7b3d-4e68-a1f0-9d8c6b4e2f73"),
            Title = "Release",
            ExternalId = "external-id",
            Status = DownloadStatus.Imported,
            ReleaseId = _release.Id,
            OutputPath = "/downloads/Release"
        };
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "season",
                    DisplayName = "Season",
                    CustomMetadataFields = []
                },
                new()
                {
                    Slug = "episode",
                    DisplayName = "Episode",
                    ParentSlug = "season",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"]
                }
            ]
        });
        _nodes.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentHierarchyItem> { Items = [_node, packed, missing] });
        _nodes.Setup(repository => repository.QueryIdsAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _nodes.Setup(repository => repository.QueryIdsAsync(
                It.Is<ContentHierarchyItemCriteria>(criteria =>
                    criteria.AncestorId == _node.Id &&
                    criteria.Fulfillment.And.Single().Values!.Contains(
                        missingFulfillment ?? FulfillmentStatus.Missing) &&
                    (criteria.ExcludeIds == null || !criteria.ExcludeIds.Contains(missing.Id))),
                It.IsAny<PagingParameter>(),
                It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([missing.Id]);
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                _release, _node, It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ReleaseFileAssignment
                {
                    FileKey = "/downloads/Release/Show.S01E01.mkv",
                    LeafContentHierarchyItemId = packed.Id
                }
            ]);
        _download.OutputPath = "/downloads/Release";
        _downloadRepository.Setup(repository => repository.ListTransferAttemptsAsync(
                _download.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([_download, imported]);
        _downloadRepository.Setup(repository => repository.PatchAsync(
                It.IsAny<DownloadPatch>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(["/downloads/Release/Show.S01E01.mkv"]);

        // Act
        Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.NoUsableContent,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.PatchAsync(
                It.IsAny<DownloadPatch>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [TestCase(FulfillmentStatus.Fulfilled)]
    [TestCase(FulfillmentStatus.Upgradable)]
    public async Task ExecuteAsync_EndsAsContentFulfilled_WhenAnotherAttemptOfTheTransferImportedItsWholeScope(
        FulfillmentStatus packedFulfillment)
    {
        // Arrange
        _node.Level = "season";
        var packed = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = _node.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e01",
            Name = "Episode 1",
            EffectiveMonitoring = MonitoringMode.Monitored,
            EffectiveRootFolderId = _node.EffectiveRootFolderId,
            ContentItem = new ContentItem { Id = Guid.NewGuid(), Fulfillment = packedFulfillment }
        };
        var fulfilled = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = _node.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e02",
            Name = "Episode 2",
            EffectiveMonitoring = MonitoringMode.Monitored,
            EffectiveRootFolderId = _node.EffectiveRootFolderId,
            ContentItem = new ContentItem { Id = Guid.NewGuid(), Fulfillment = FulfillmentStatus.Fulfilled }
        };
        var imported = new Download
        {
            Id = new Guid("5c2e9a41-7b3d-4e68-a1f0-9d8c6b4e2f73"),
            Title = "Release",
            ExternalId = "external-id",
            Status = DownloadStatus.Imported,
            ReleaseId = _release.Id,
            OutputPath = "/downloads/Release"
        };
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "season",
                    DisplayName = "Season",
                    CustomMetadataFields = []
                },
                new()
                {
                    Slug = "episode",
                    DisplayName = "Episode",
                    ParentSlug = "season",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"]
                }
            ]
        });
        _nodes.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentHierarchyItem> { Items = [_node, packed, fulfilled] });
        _nodes.Setup(repository => repository.QueryIdsAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _nodes.Setup(repository => repository.QueryIdsAsync(
                It.Is<ContentHierarchyItemCriteria>(criteria =>
                    criteria.AncestorId == _node.Id &&
                    criteria.Fulfillment.And.Single().Values!.Contains(packedFulfillment) &&
                    (criteria.ExcludeIds == null || !criteria.ExcludeIds.Contains(packed.Id))),
                It.IsAny<PagingParameter>(),
                It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([packed.Id]);
        _evaluation.Setup(service => service.AssessForContentAsync(
                _release,
                It.IsAny<IReadOnlyList<ContentFact>>(),
                packed.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseAssessment { MatchResult = ReleaseMatchResult.Confident, IsAcceptable = false });
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                _release, _node, It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ReleaseFileAssignment
                {
                    FileKey = "/downloads/Release/Show.S01E01.mkv",
                    LeafContentHierarchyItemId = packed.Id
                }
            ]);
        _download.OutputPath = "/downloads/Release";
        _downloadRepository.Setup(repository => repository.ListTransferAttemptsAsync(
                _download.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([_download, imported]);
        _downloadRepository.Setup(repository => repository.PatchAsync(
                It.IsAny<DownloadPatch>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(["/downloads/Release/Show.S01E01.mkv"]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.PatchAsync(
                It.Is<DownloadPatch>(patch =>
                    patch.Id == _download.Id &&
                    patch.Status!.Value == DownloadStatus.Cancelled &&
                    patch.StatusReason!.Value == "Content fulfilled"),
                null,
                It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                It.IsAny<Guid>(),
                It.IsAny<DownloadStatus>(),
                It.IsAny<DownloadFailureReason>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public void ExecuteAsync_FailsWithNoUsableContent_WhenNoOtherAttemptOfTheTransferImported()
    {
        // Arrange
        _node.Level = "season";
        var packed = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = _node.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e01",
            Name = "Episode 1",
            EffectiveMonitoring = MonitoringMode.Monitored,
            EffectiveRootFolderId = _node.EffectiveRootFolderId,
            ContentItem = new ContentItem { Id = Guid.NewGuid(), Fulfillment = FulfillmentStatus.Fulfilled }
        };
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "season",
                    DisplayName = "Season",
                    CustomMetadataFields = []
                },
                new()
                {
                    Slug = "episode",
                    DisplayName = "Episode",
                    ParentSlug = "season",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"]
                }
            ]
        });
        _nodes.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentHierarchyItem> { Items = [_node, packed] });
        _nodes.Setup(repository => repository.QueryIdsAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                _release, _node, It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ReleaseFileAssignment
                {
                    FileKey = "/downloads/Release/Show.S01E01.mkv",
                    LeafContentHierarchyItemId = packed.Id
                }
            ]);
        _download.OutputPath = "/downloads/Release";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(["/downloads/Release/Show.S01E01.mkv"]);

        // Act
        Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.NoUsableContent,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.PatchAsync(
                It.IsAny<DownloadPatch>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public void ExecuteAsync_FailsWithNoUsableContent_WhenThePackHasNoFileForItsScopedEpisode()
    {
        // Arrange
        _node.Level = "season";
        var packed = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = _node.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e01",
            Name = "Episode 1",
            EffectiveMonitoring = MonitoringMode.Monitored,
            EffectiveRootFolderId = _node.EffectiveRootFolderId,
            ContentItem = new ContentItem { Id = Guid.NewGuid(), Fulfillment = FulfillmentStatus.Fulfilled }
        };
        var scoped = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = _node.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e02",
            Name = "Episode 2",
            EffectiveMonitoring = MonitoringMode.Monitored,
            EffectiveRootFolderId = _node.EffectiveRootFolderId
        };
        var imported = new Download
        {
            Id = new Guid("5c2e9a41-7b3d-4e68-a1f0-9d8c6b4e2f73"),
            Title = "Release",
            ExternalId = "external-id",
            Status = DownloadStatus.Imported,
            ReleaseId = _release.Id,
            OutputPath = "/downloads/Release"
        };
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "season",
                    DisplayName = "Season",
                    CustomMetadataFields = []
                },
                new()
                {
                    Slug = "episode",
                    DisplayName = "Episode",
                    ParentSlug = "season",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"]
                }
            ]
        });
        _scopes.Setup(repository => repository.QueryAsync(
                It.IsAny<DownloadScopeQuery>(), It.IsAny<PagingParameter>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<DownloadScope>
            {
                Items = [new DownloadScope { DownloadId = _download.Id, ContentHierarchyItemId = scoped.Id }]
            });
        _nodes.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentHierarchyItem> { Items = [_node, packed, scoped] });
        _nodes.Setup(repository => repository.QueryIdsAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _nodes.Setup(repository => repository.QueryIdsAsync(
                It.Is<ContentHierarchyItemCriteria>(criteria =>
                    criteria.Ids != null &&
                    criteria.Ids.Contains(scoped.Id) &&
                    criteria.LeafOnly == true &&
                    criteria.Fulfillment.And.Single().Values!.Contains(FulfillmentStatus.Missing)),
                It.IsAny<PagingParameter>(),
                It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([scoped.Id]);
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                _release, _node, It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ReleaseFileAssignment
                {
                    FileKey = "/downloads/Release/Show.S01E01.mkv",
                    LeafContentHierarchyItemId = packed.Id
                }
            ]);
        _download.OutputPath = "/downloads/Release";
        _downloadRepository.Setup(repository => repository.ListTransferAttemptsAsync(
                _download.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([_download, imported]);
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(["/downloads/Release/Show.S01E01.mkv"]);

        // Act
        Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.NoUsableContent,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.PatchAsync(
                It.IsAny<DownloadPatch>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_LocksTheTransferAttemptsInTheirListedOrder_WhenTheImportStarts()
    {
        // Arrange
        var sibling = new Download
        {
            Id = new Guid("5c2e9a41-7b3d-4e68-a1f0-9d8c6b4e2f73"),
            Title = "Release",
            ExternalId = "external-id",
            Status = DownloadStatus.Imported,
            ReleaseId = _release.Id,
            OutputPath = "/downloads/new.mkv"
        };
        var calls = new List<string>();
        _downloadRepository.Setup(repository => repository.ListTransferAttemptsAsync(
                _download.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([sibling, _download]);
        _downloadRepository.Setup(repository => repository.LockAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback((Guid id, CancellationToken _) => calls.Add(id.ToString("D")))
            .Returns(Task.CompletedTask);
        _downloadRepository.Setup(repository => repository.MarkImportingAsync(
                _download.Id, It.IsAny<DateTime>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback(() => calls.Add("MarkImporting"))
            .ReturnsAsync(false);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        Assert.That(
            calls,
            Is.EqualTo(
            [
                "5c2e9a41-7b3d-4e68-a1f0-9d8c6b4e2f73",
                "3d7b1e88-2a4c-4f51-9a6d-0b8e5c4f2a19",
                "MarkImporting"
            ]));
    }

    [Test]
    public void ExecuteAsync_KeepsExistingFile_WhenDownloadHoldsOnlyExtras()
    {
        // Arrange
        _download.OutputPath = "/downloads/Release";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(
            [
                "/downloads/Release/Featurettes/Making Of.mkv",
                "/downloads/Release/Featurettes/Interview.mkv"
            ]);

        // Act
        Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _downloadRepository.Verify(repository => repository.MarkFailedAsync(
                _download.Id,
                DownloadStatus.Failed,
                DownloadFailureReason.NoUsableContent,
                "No file matched content that needs it. Skipped 2 files: 2 extra. Making Of.mkv (extra); " +
                    "Interview.mkv (extra)",
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            _downloadRepository.Verify(repository => repository.MarkImportedAsync(
                _download.Id, It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Never);
        }
    }

    [TestCase("/downloads/Release/Featurettes/Making Of.mkv")]
    [TestCase("/downloads/Release/Deleted Scenes/Alternate Ending.mkv")]
    [TestCase("/downloads/Release/Behind The Scenes/Crew.mkv")]
    [TestCase("/downloads/Release/Extras/Gag Reel.mkv")]
    [TestCase("/downloads/Release/Shorts/1) Short.mkv")]
    [TestCase("/downloads/Release/Sample/Clip.mkv")]
    [TestCase("/downloads/Release/Movie-featurette.mkv")]
    [TestCase("/downloads/Release/Movie-deleted.mkv")]
    [TestCase("/downloads/Release/Movie-trailer.mkv")]
    [TestCase("/downloads/Release/Bonus Features/Commentary.mkv")]
    [TestCase("/downloads/Release/Special Features/Cast.mkv")]
    [TestCase("/downloads/Release/Samples/Clip.mkv")]
    [TestCase("/downloads/Release/Movie-scene.mkv")]
    [TestCase("/downloads/Release/Movie-short.mkv")]
    [TestCase("/downloads/Release/Movie-other.mkv")]
    [TestCase("/downloads/Release/Interviews/Director.mkv")]
    [TestCase("/downloads/Release/Other/Clip.mkv")]
    [TestCase("/downloads/Release/Scenes/Clip.mkv")]
    [TestCase("/downloads/Release/Trailers/Teaser.mkv")]
    [TestCase("/downloads/Release/Movie-behindthescenes.mkv")]
    [TestCase("/downloads/Release/Movie-interview.mkv")]
    [TestCase("/downloads/Release/trailer.mkv")]
    [TestCase("/downloads/Release/Movie.sample.mkv")]
    [TestCase("/downloads/Release/Movie.sample.1080p.mkv")]
    [TestCase("/downloads/Release/Movie [sample].mkv")]
    [TestCase("/downloads/Release/sample.mkv")]
    public async Task ExecuteAsync_SkipsExtra_WhenDownloadHoldsTheFilmAndAnExtra(string extra)
    {
        // Arrange
        _download.OutputPath = "/downloads/Release";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(["/downloads/Release/Movie.mkv", extra]);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                _node.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid _, FileInfo file, MediaInfo? _, CancellationToken _) => new ContentRename
            {
                Original = file,
                Rename = new FileInfo("/library/" + file.Name),
                Item = _node
            });
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "ImportDryRun" &&
                    record.Detail!.StartsWith($"Dry run: move {extra} ", StringComparison.Ordinal)),
                It.IsAny<CancellationToken>()), Times.Never);
            _progress.Verify(progress => progress.Report(
                1, "Dry run: move 1 file(s). The audit history of the download holds the plan."), Times.Once);
        }
    }

    [TestCase("/downloads/Release/The Big Short.mkv")]
    [TestCase("/downloads/Release/Scenes from a Marriage.mkv")]
    [TestCase("/downloads/Release/Movie-GROUP.mkv")]
    [TestCase("/downloads/Release/Specials/Movie.mkv")]
    public async Task ExecuteAsync_ImportsTheFilm_WhenItsNameOnlyResemblesAnExtra(string film)
    {
        // Arrange
        _download.OutputPath = "/downloads/Release";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release")).Returns([film]);
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        _progress.Verify(progress => progress.Report(
            1, "Dry run: move 1 file(s). The audit history of the download holds the plan."), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_DeletesSupersededRowOnRetry_WhenTheRowDeleteFailsAfterTheFileDelete()
    {
        // Arrange
        _downloadRepository.Setup(repository => repository.MarkImportedAsync(
                _download.Id, It.IsAny<Guid?>(), It.IsAny<int>(), It.IsAny<DateTime>(), It.IsAny<DateTime>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, Guid?, int, DateTime, DateTime, Guid?, CancellationToken>((_, _, _, _, _, _, _) =>
                _download.Status = DownloadStatus.Imported).Returns(Task.CompletedTask);
        _downloadRepository.Setup(repository => repository.SetImportRecoveryStateAsync(
                _download.Id, It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<DateTime>(), It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, string?, string?, DateTime, Guid?, CancellationToken>((_, state, _, _, _, _) =>
                _download.ImportRecoveryState = state).Returns(Task.CompletedTask);
        _mediaFiles.SetupSequence(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The database is unavailable."))
            .ReturnsAsync(true);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(_download.ImportRecoveryState, Is.Null);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Exactly(2));
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "SupersedeUpgrade"),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_KeepsSupersededFile_WhenTheFileChangesBeforeItIsDeleted()
    {
        // Arrange
        _fileSystem.SetupSequence(fileSystem => fileSystem.GetFileVersion("/library/old.mkv"))
            .Returns("superseded-version")
            .Returns("replaced-version");

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Never);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_DeletesSupersededFile_WhenTheImportedFileChangesBeforeCleanup()
    {
        // Arrange
        _fileSystem.SetupSequence(fileSystem => fileSystem.GetFileVersion(new FileInfo("/library/new.mkv").FullName))
            .Returns("owned-version")
            .Returns("rewritten-version");
        _mediaFiles.Setup(repository => repository.DeleteAsync(_priorFile.Id, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Once);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_SupersedesOnlyEpisodesWithAPlacedPrimaryFile_WhenASeasonPackReplacesSeveralEpisodes()
    {
        // Arrange
        _node.Level = "season";
        _rootFolder.DefaultImportCollisionMode = ImportCollisionMode.Skip;
        ContentHierarchyItem[] episodes =
        [
            new()
            {
                Id = Guid.NewGuid(),
                ParentId = _node.Id,
                ContentType = "type-a",
                Level = "episode",
                Slug = "s01e01",
                Name = "Episode 1",
                EffectiveRootFolderId = _node.EffectiveRootFolderId
            },
            new()
            {
                Id = Guid.NewGuid(),
                ParentId = _node.Id,
                ContentType = "type-a",
                Level = "episode",
                Slug = "s01e02",
                Name = "Episode 2",
                EffectiveRootFolderId = _node.EffectiveRootFolderId
            },
            new()
            {
                Id = Guid.NewGuid(),
                ParentId = _node.Id,
                ContentType = "type-a",
                Level = "episode",
                Slug = "s01e03",
                Name = "Episode 3",
                EffectiveRootFolderId = _node.EffectiveRootFolderId
            }
        ];
        ContentItem[] items =
        [
            new()
            {
                Id = Guid.NewGuid(),
                ContentHierarchyItemId = episodes[0].Id,
                Fulfillment = FulfillmentStatus.Upgradable
            },
            new()
            {
                Id = Guid.NewGuid(),
                ContentHierarchyItemId = episodes[1].Id,
                Fulfillment = FulfillmentStatus.Upgradable
            },
            new()
            {
                Id = Guid.NewGuid(),
                ContentHierarchyItemId = episodes[2].Id,
                Fulfillment = FulfillmentStatus.Upgradable
            }
        ];
        MediaFile[] priors =
        [
            new()
            {
                Id = Guid.NewGuid(),
                ContentItemId = items[0].Id,
                FilePath = "/library/Show.S01E01.old.mkv",
                FileKind = "Video"
            },
            new()
            {
                Id = Guid.NewGuid(),
                ContentItemId = items[1].Id,
                FilePath = "/library/Show.S01E02.old.mkv",
                FileKind = "Video"
            },
            new()
            {
                Id = Guid.NewGuid(),
                ContentItemId = items[2].Id,
                FilePath = "/library/Show.S01E03.old.mkv",
                FileKind = "Video"
            }
        ];
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "season",
                    DisplayName = "Season",
                    CustomMetadataFields = []
                },
                new()
                {
                    Slug = "episode",
                    DisplayName = "Episode",
                    ParentSlug = "season",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"],
                    AcceptedSidecarTypes = [".srt"]
                }
            ]
        });
        _fileSystem.Setup(fileSystem => fileSystem.MatchesAnyFileTypeAsync(
                It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string path, IReadOnlyList<string>? types, CancellationToken _) =>
                types?.Any(type => path.EndsWith(type, StringComparison.OrdinalIgnoreCase)) == true);
        _nodes.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentHierarchyItem> { Items = [_node, .. episodes] });
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                _release, _node, It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ReleaseFileAssignment
                {
                    FileKey = "/downloads/Release/Show.S01E01.mkv",
                    LeafContentHierarchyItemId = episodes[0].Id
                },
                new ReleaseFileAssignment
                {
                    FileKey = "/downloads/Release/Show.S01E02.mkv",
                    LeafContentHierarchyItemId = episodes[1].Id
                },
                new ReleaseFileAssignment
                {
                    FileKey = "/downloads/Release/Show.S01E03.mkv",
                    LeafContentHierarchyItemId = episodes[2].Id
                }
            ]);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                episodes[0].Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/Release/Show.S01E01.mkv"),
                Rename = new FileInfo("/library/Show.S01E01.mkv"),
                Item = episodes[0]
            });
        _content.Setup(service => service.GetOrCreateContentItemAsync(
                episodes[0].Id, It.IsAny<DateTime>(), It.IsAny<Guid?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(items[0]);
        _mediaFiles.Setup(repository => repository.QueryAsync(
                It.Is<MediaFileQuery>(query => query.ContentItemIds!.Contains(items[0].Id)),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<MediaFile> { Items = [priors[0]] });
        _mediaFiles.Setup(repository => repository.DeleteAsync(priors[0].Id, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                episodes[1].Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/Release/Show.S01E02.mkv"),
                Rename = new FileInfo("/library/Show.S01E02.mkv"),
                Item = episodes[1]
            });
        _content.Setup(service => service.GetOrCreateContentItemAsync(
                episodes[1].Id, It.IsAny<DateTime>(), It.IsAny<Guid?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(items[1]);
        _mediaFiles.Setup(repository => repository.QueryAsync(
                It.Is<MediaFileQuery>(query => query.ContentItemIds!.Contains(items[1].Id)),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<MediaFile> { Items = [priors[1]] });
        _mediaFiles.Setup(repository => repository.DeleteAsync(priors[1].Id, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                episodes[2].Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/Release/Show.S01E03.mkv"),
                Rename = new FileInfo("/library/Show.S01E03.mkv"),
                Item = episodes[2]
            });
        _content.Setup(service => service.GetOrCreateContentItemAsync(
                episodes[2].Id, It.IsAny<DateTime>(), It.IsAny<Guid?>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(items[2]);
        _mediaFiles.Setup(repository => repository.QueryAsync(
                It.Is<MediaFileQuery>(query => query.ContentItemIds!.Contains(items[2].Id)),
                It.IsAny<PagingParameter>(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<MediaFile> { Items = [priors[2]] });
        _mediaFiles.Setup(repository => repository.DeleteAsync(priors[2].Id, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _download.OutputPath = "/downloads/Release";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(
            [
                "/downloads/Release/Show.S01E01.mkv",
                "/downloads/Release/Show.S01E02.mkv",
                "/downloads/Release/Show.S01E03.mkv",
                "/downloads/Release/Show.S01E03.en.srt"
            ]);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/Show.S01E01.mkv").FullName))
            .Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/Show.S01E02.mkv").FullName))
            .Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.FileExists(new FileInfo("/library/Show.S01E03.en.srt").FullName))
            .Returns(false);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/Show.S01E01.old.mkv"), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/Show.S01E02.old.mkv"), Times.Once);
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/Show.S01E03.old.mkv"), Times.Never);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                priors[0].Id, null, It.IsAny<CancellationToken>()), Times.Once);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                priors[1].Id, null, It.IsAny<CancellationToken>()), Times.Once);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                priors[2].Id, null, It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Test]
    public async Task ExecuteAsync_KeepsSupersededRow_WhenTheFileIsMissingAndTheRootCannotBeListed()
    {
        // Arrange
        _fileSystem.Setup(fileSystem => fileSystem.FileExists("/library/old.mkv")).Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFileSystemEntries(_rootFolder.Path))
            .Throws(new IOException("The network path was not found."));

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Never);
            _auditRecords.Verify(repository => repository.CreateAsync(
                It.Is<AuditRecord>(record => record.Operation == "FileDeleteFailed" &&
                    record.EntityId == _priorFile.Id.ToString()),
                It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_DeletesSupersededRow_WhenTheFileIsMissingAndTheRootCanBeListed()
    {
        // Arrange
        _fileSystem.Setup(fileSystem => fileSystem.FileExists("/library/old.mkv")).Returns(false);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFileSystemEntries(_rootFolder.Path))
            .Returns(["/library/new.mkv"]);

        // Act
        await _subject.ExecuteAsync(_jobContext).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            _fileSystem.Verify(fileSystem => fileSystem.DeleteFile("/library/old.mkv"), Times.Never);
            _mediaFiles.Verify(repository => repository.DeleteAsync(
                _priorFile.Id, null, It.IsAny<CancellationToken>()), Times.Once);
        }
    }

    [Test]
    public async Task ExecuteAsync_BindsTheSpecialToItsEpisode_WhenASeasonPackHoldsItInAnExtrasFolder()
    {
        // Arrange
        _node.Level = "season";
        var episode = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = _node.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s00e03",
            Name = "Behind the Scenes",
            EffectiveRootFolderId = _node.EffectiveRootFolderId
        };
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "season",
                    DisplayName = "Season",
                    CustomMetadataFields = []
                },
                new()
                {
                    Slug = "episode",
                    DisplayName = "Episode",
                    ParentSlug = "season",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv"]
                }
            ]
        });
        _nodes.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentHierarchyItemCriteria>(), It.IsAny<PagingParameter>(), It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentHierarchyItem> { Items = [_node, episode] });
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                _release, _node, It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ReleaseFileAssignment
                {
                    FileKey = "/downloads/Release/Extras/Show.S00E03.Behind.the.Scenes.mkv",
                    LeafContentHierarchyItemId = episode.Id
                }
            ]);
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                episode.Id, It.IsAny<FileInfo>(), It.IsAny<MediaInfo?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/Release/Extras/Show.S00E03.Behind.the.Scenes.mkv"),
                Rename = new FileInfo("/library/Show.S00E03.mkv"),
                Item = episode
            });
        _download.OutputPath = "/downloads/Release";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(["/downloads/Release/Extras/Show.S00E03.Behind.the.Scenes.mkv"]);
        var context = _jobContext with
        {
            Parameters = new Dictionary<string, string>(_jobContext.Parameters) { ["dryRun"] = "true" }
        };

        // Act
        await _subject.ExecuteAsync(context).ConfigureAwait(false);

        // Assert
        _progress.Verify(progress => progress.Report(
            1, "Dry run: move 1 file(s). The audit history of the download holds the plan."), Times.Once);
    }

    [TestCaseSource(nameof(ScopedItemFiles))]
    public void ExecuteAsync_BindsOnlyTheScopedItemsFiles_WhenTheDownloadIsScopedToOneItem(
        string[] files,
        string[] expectedBound,
        string? expectedFailure,
        IResolveConstraint expectedOutcome)
    {
        // Arrange
        var season = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ContentType = "type-a",
            Level = "season",
            Slug = "s01",
            Name = "Season 1",
            EffectiveRootFolderId = _node.EffectiveRootFolderId
        };
        var first = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = season.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e01",
            Name = "Episode 1",
            EffectiveRootFolderId = _node.EffectiveRootFolderId
        };
        var second = new ContentHierarchyItem
        {
            Id = Guid.NewGuid(),
            ParentId = season.Id,
            ContentType = "type-a",
            Level = "episode",
            Slug = "s01e02",
            Name = "Episode 2",
            EffectiveRootFolderId = _node.EffectiveRootFolderId
        };
        _node.ParentId = season.Id;
        _node.Level = "episode";
        _node.Slug = "s01e03";
        _node.Name = "Episode 3";
        var matcher = new Mock<IReleaseMatchContentTypeDefinitionProvider>();
        matcher.Setup(provider => provider.IsMatch(
                It.Is<ContentTarget>(target => target.Item.Id == first.Id),
                It.IsAny<IReadOnlyList<IReadOnlyList<ContentFact>>>(),
                It.Is<Release>(release => release.Title == "Show.S01E01.mkv"),
                It.IsAny<IReadOnlyList<ContentFact>>()))
            .Returns(ReleaseMatchResult.Confident);
        matcher.Setup(provider => provider.IsMatch(
                It.Is<ContentTarget>(target => target.Item.Id == second.Id),
                It.IsAny<IReadOnlyList<IReadOnlyList<ContentFact>>>(),
                It.Is<Release>(release => release.Title == "Show.S01E02.mkv"),
                It.IsAny<IReadOnlyList<ContentFact>>()))
            .Returns(ReleaseMatchResult.Confident);
        matcher.Setup(provider => provider.IsMatch(
                It.Is<ContentTarget>(target => target.Item.Id == _node.Id),
                It.IsAny<IReadOnlyList<IReadOnlyList<ContentFact>>>(),
                It.Is<Release>(release => release.Title == "Show.S01E03.mkv"),
                It.IsAny<IReadOnlyList<ContentFact>>()))
            .Returns(ReleaseMatchResult.Confident);
        matcher.Setup(provider => provider.IsMatch(
                It.IsAny<ContentTarget>(),
                It.IsAny<IReadOnlyList<IReadOnlyList<ContentFact>>>(),
                It.Is<Release>(release => release.Title == "Show.S01.Gag.Reel.mkv"),
                It.IsAny<IReadOnlyList<ContentFact>>()))
            .Returns(ReleaseMatchResult.Confident);
        matcher.Setup(provider => provider.IsMatch(
                It.IsAny<ContentTarget>(),
                It.IsAny<IReadOnlyList<IReadOnlyList<ContentFact>>>(),
                It.Is<Release>(release =>
                    release.Title == "The Martian - 01.mp3" || release.Title == "The Martian - 02.mp3"),
                It.IsAny<IReadOnlyList<ContentFact>>()))
            .Returns(ReleaseMatchResult.Indeterminate);
        _registry.Setup(registry => registry.FindProviderFor("type-a")).Returns(matcher.Object);
        _registry.Setup(registry => registry.GetDefinitionFor("type-a")).Returns(new ContentTypeDefinition
        {
            Slug = "type-a",
            DisplayName = "Type A",
            LevelDefinitions =
            [
                new()
                {
                    Slug = "season",
                    DisplayName = "Season",
                    CustomMetadataFields = []
                },
                new()
                {
                    Slug = "episode",
                    DisplayName = "Episode",
                    ParentSlug = "season",
                    CustomMetadataFields = [],
                    AcceptedFileTypes = [".mkv", ".mp3"]
                }
            ]
        });
        _nodes.Setup(repository => repository.GetByIdAsync(season.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(season);
        _nodes.Setup(repository => repository.GetLineageAsync(first.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([first, season]);
        _nodes.Setup(repository => repository.GetLineageAsync(second.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([second, season]);
        _nodes.Setup(repository => repository.GetLineageAsync(_node.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([_node, season]);
        _nodes.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentHierarchyItemCriteria>(),
                It.IsAny<PagingParameter>(),
                It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentHierarchyItem> { Items = [first, second, _node] });
        var metadata = new Mock<IMaterializedMetadataRepository>();
        metadata.Setup(repository => repository.QueryAsync(
                It.IsAny<MetadataCriteria>(),
                It.IsAny<PagingParameter>(),
                It.IsAny<SortParameter?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<MaterializedMetadata>());
        var evaluation = new ReleaseEvaluationService(
            _nodes.Object,
            metadata.Object,
            Mock.Of<IReleaseRepository>(),
            _downloadRepository.Object,
            Mock.Of<IQualityTierListRepository>(),
            _registry.Object,
            [],
            TimeProvider.System,
            _fileSystem.Object,
            NullLogger<ReleaseEvaluationService>.Instance);
        _evaluation.Setup(service => service.AssignFilesToLeavesAsync(
                It.IsAny<Release>(),
                season,
                It.IsAny<IReadOnlyList<ContentHierarchyItem>>(),
                It.IsAny<IReadOnlyList<ReleaseFileRef>>(),
                It.IsAny<CancellationToken>()))
            .Returns<
                Release,
                ContentHierarchyItem,
                IReadOnlyList<ContentHierarchyItem>,
                IReadOnlyList<ReleaseFileRef>,
                CancellationToken>(evaluation.AssignFilesToLeavesAsync);
        var bound = new List<string>();
        _contentFiles.Setup(service => service.PreviewRenameAsync(
                _node.Id,
                It.IsAny<FileInfo>(),
                It.IsAny<MediaInfo?>(),
                It.IsAny<CancellationToken>()))
            .Callback<Guid, FileInfo, MediaInfo?, CancellationToken>((_, file, _, _) => bound.Add(file.Name))
            .ReturnsAsync(new ContentRename
            {
                Original = new FileInfo("/downloads/new.mkv"),
                Rename = new FileInfo("/library/new.mkv"),
                Item = _node
            });
        string? failure = null;
        _downloadRepository.Setup(repository => repository.MarkFailedAsync(
                _download.Id,
                It.IsAny<DownloadStatus>(),
                It.IsAny<DownloadFailureReason>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .Callback<
                Guid,
                DownloadStatus,
                DownloadFailureReason,
                string,
                string,
                string,
                DateTime,
                Guid?,
                Guid?,
                CancellationToken>((_, status, _, reason, _, _, _, _, _, _) =>
            {
                _download.Status = status;
                failure = reason;
            })
            .ReturnsAsync(true);
        _download.OutputPath = "/downloads/Release";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(files);

        // Act
        Assert.That(() => _subject.ExecuteAsync(_jobContext), expectedOutcome);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(bound, Is.EquivalentTo(expectedBound));
            Assert.That(failure, Is.EqualTo(expectedFailure));
        }
    }

    [Test]
    public void ExecuteAsync_EndsFailureReasonWithTheRemainingCount_WhenTheSkippedFilesExceedTheLimit()
    {
        // Arrange
        string? failure = null;
        _downloadRepository.Setup(repository => repository.MarkFailedAsync(
                _download.Id,
                It.IsAny<DownloadStatus>(),
                It.IsAny<DownloadFailureReason>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<DateTime>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<CancellationToken>()))
            .Callback<
                Guid,
                DownloadStatus,
                DownloadFailureReason,
                string,
                string,
                string,
                DateTime,
                Guid?,
                Guid?,
                CancellationToken>((_, status, _, reason, _, _, _, _, _, _) =>
            {
                _download.Status = status;
                failure = reason;
            })
            .ReturnsAsync(true);
        _download.OutputPath = "/downloads/Release";
        _fileSystem.Setup(fileSystem => fileSystem.DirectoryExists("/downloads/Release")).Returns(true);
        _fileSystem.Setup(fileSystem => fileSystem.EnumerateFiles("/downloads/Release"))
            .Returns(
            [
                .. Enumerable.Range(1, 40).Select(index =>
                    $"/downloads/Release/Featurettes/Show.Name.Kontrollverlust.German.1080p.x264-GROUP.{index:00}.mkv")
            ]);

        // Act
        Assert.CatchAsync<InvalidOperationException>(() => _subject.ExecuteAsync(_jobContext));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Has.Length.LessThanOrEqualTo(1024));
            Assert.That(failure, Does.StartWith("No file matched content that needs it. Skipped 40 files: 40 extra. "));
            Assert.That(failure, Does.Match(@"\(extra\) …and \d+ more$"));
        }
    }
}
