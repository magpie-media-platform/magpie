using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Repositories;
using Magpie.Core.Content;
using Magpie.Models.Api;
using Magpie.Models.Arguments;
using Magpie.Models.Data;
using Magpie.Models.Enums;
using Magpie.Models.Paging;
using Magpie.Sdk.Services;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Content;

[TestFixture]
public sealed class ContentFileServiceDeleteTests
{
    private static readonly Guid NodeId = new("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid OwnerId = new("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid CoveredId = new("aaaaaaaa-0000-0000-0000-000000000003");
    private static readonly Guid OtherId = new("aaaaaaaa-0000-0000-0000-000000000004");
    private static readonly Guid WorseId = new("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid BetterId = new("bbbbbbbb-0000-0000-0000-000000000002");

    private Mock<IFileSystem> _fileSystem = null!;
    private Mock<IMediaFileRepository> _mediaFiles = null!;
    private MediaFile _worse = null!;
    private MediaFile _better = null!;
    private MediaFileCleanupRow _planned = null!;
    private ContentFileService _subject = null!;

    public static IEnumerable<TestCaseData> ChangedFiles()
    {
        yield return new TestCaseData(null).SetArgDisplayNames("removed");
        yield return new TestCaseData(new MediaFile
        {
            Id = WorseId,
            ContentItemId = OwnerId,
            FileKind = "Video",
            FilePath = "/media/renamed.mkv",
            Coverage = { new() { MediaFileId = WorseId, ContentItemId = CoveredId } }
        }).SetArgDisplayNames("renamed");
        yield return new TestCaseData(new MediaFile
        {
            Id = WorseId,
            ContentItemId = OtherId,
            FileKind = "Video",
            FilePath = "/media/worse.mkv",
            Coverage = { new() { MediaFileId = WorseId, ContentItemId = CoveredId } }
        }).SetArgDisplayNames("reassigned");
        yield return new TestCaseData(new MediaFile
        {
            Id = WorseId,
            ContentItemId = OwnerId,
            FileKind = "Video",
            FilePath = "/media/worse.mkv",
            Coverage = { new() { MediaFileId = WorseId, ContentItemId = OtherId } }
        }).SetArgDisplayNames("covers another item");
    }

    public static IEnumerable<TestCaseData> UnusableCopies()
    {
        yield return new TestCaseData(null).SetArgDisplayNames("removed");
        yield return new TestCaseData(new MediaFile
        {
            Id = BetterId,
            ContentItemId = OwnerId,
            FileKind = "Video",
            FilePath = "/media/renamed.mkv",
            Coverage = { new() { MediaFileId = BetterId, ContentItemId = CoveredId } }
        }).SetArgDisplayNames("renamed");
        yield return new TestCaseData(new MediaFile
        {
            Id = BetterId,
            ContentItemId = OtherId,
            FileKind = "Video",
            FilePath = "/media/better.mkv",
            Coverage = { new() { MediaFileId = BetterId, ContentItemId = CoveredId } }
        }).SetArgDisplayNames("reassigned");
        yield return new TestCaseData(new MediaFile
        {
            Id = BetterId,
            ContentItemId = OwnerId,
            FileKind = "Video",
            FilePath = "/media/better.mkv"
        }).SetArgDisplayNames("misses an item");
    }

    [SetUp]
    public void SetUp()
    {
        _worse = new MediaFile
        {
            Id = WorseId,
            ContentItemId = OwnerId,
            FileKind = "Video",
            FilePath = "/media/worse.mkv",
            Coverage = { new() { MediaFileId = WorseId, ContentItemId = CoveredId } }
        };
        _better = new MediaFile
        {
            Id = BetterId,
            ContentItemId = OwnerId,
            FileKind = "Video",
            FilePath = "/media/better.mkv",
            Coverage = { new() { MediaFileId = BetterId, ContentItemId = CoveredId } }
        };
        _planned = new MediaFileCleanupRow
        {
            CurrentItemId = NodeId,
            CurrentItem = "Episode",
            MediaFileId = WorseId,
            FilePath = _worse.FilePath,
            KeepMediaFileId = BetterId,
            KeepFilePath = _better.FilePath,
            Action = MediaFileCleanupAction.Delete,
            Reason = "A better copy stays."
        };
        var node = new ContentHierarchyItem
        {
            Id = NodeId,
            ContentType = "tv",
            Level = "episode",
            Slug = "episode",
            Name = "Episode"
        };
        var owner = new ContentItem { Id = OwnerId, ContentHierarchyItemId = NodeId };
        var hierarchyItems = new Mock<IContentHierarchyItemRepository> { CallBase = true };
        hierarchyItems.Setup(repository => repository.GetByIdAsync(NodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(node);
        hierarchyItems.Setup(repository => repository.GetLineageAsync(NodeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([node]);
        var contentItems = new Mock<IContentRepository> { CallBase = true };
        contentItems.Setup(repository => repository.GetByIdAsync(OwnerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(owner);
        contentItems.Setup(repository => repository.QueryAsync(
                It.IsAny<ContentItemQuery>(), It.IsAny<PagingParameter>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedList<ContentItem> { Items = [owner], TotalItems = 1 });
        _mediaFiles = new Mock<IMediaFileRepository> { CallBase = true };
        _mediaFiles.Setup(repository => repository.GetByIdAsync(WorseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_worse);
        _mediaFiles.Setup(repository => repository.GetByIdAsync(BetterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_better);
        _mediaFiles.Setup(repository => repository.DeleteAsync(
                WorseId, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _fileSystem = new Mock<IFileSystem>();
        _fileSystem.Setup(system => system.FileExists(It.IsAny<string>())).Returns(true);
        var transactions = new Mock<ITransactionManager>();
        transactions.Setup(manager => manager.ExecuteWithTransactionAsync(
                It.IsAny<Func<CancellationToken, Task<DeleteContentFileResult>>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task<DeleteContentFileResult>> operation, CancellationToken token) =>
                operation(token));
        _subject = new ContentFileService(
            hierarchyItems.Object,
            Mock.Of<IMetadataContainerRepository>(),
            Mock.Of<IRootFolderRepository>(),
            Mock.Of<IContentTypeRegistry>(),
            Mock.Of<ISubjectKindRegistry>(),
            _fileSystem.Object,
            _mediaFiles.Object,
            contentItems.Object,
            Mock.Of<IAuditRecordRepository>(),
            transactions.Object,
            TimeProvider.System,
            NullLogger<ContentFileService>.Instance);
    }

    [TestCaseSource(nameof(ChangedFiles))]
    public async Task DeleteAsync_KeepsTheFile_WhenItChangesBeforeTheDelete(MediaFile? current)
    {
        // Arrange
        _mediaFiles.SetupSequence(repository => repository.GetByIdAsync(WorseId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_worse)
            .ReturnsAsync(current);

        // Act
        var result = await _subject.DeleteAsync(NodeId, WorseId, null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Deleted, Is.False);
            _fileSystem.Verify(system => system.DeleteFile(It.IsAny<string>()), Times.Never);
            _mediaFiles.Verify(
                repository => repository.DeleteAsync(
                    It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }
    }

    [Test]
    public async Task DeleteSupersededAsync_DeletesTheFile_WhenTheBetterCopyCoversEveryItem()
    {
        // Act
        var result = await _subject.DeleteSupersededAsync(_planned, null).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Deleted, Is.True);
            _fileSystem.Verify(system => system.DeleteFile(_worse.FilePath), Times.Once);
            _fileSystem.Verify(system => system.DeleteFile(_better.FilePath), Times.Never);
        }
    }

    [TestCaseSource(nameof(UnusableCopies))]
    public void DeleteSupersededAsync_KeepsTheFile_WhenTheBetterCopyCannotReplaceIt(MediaFile? better)
    {
        // Arrange
        _mediaFiles.Setup(repository => repository.GetByIdAsync(BetterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(better);

        // Act
        Assert.ThrowsAsync<InvalidOperationException>(() => _subject.DeleteSupersededAsync(_planned, null));

        // Assert
        _fileSystem.Verify(system => system.DeleteFile(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public void DeleteSupersededAsync_KeepsTheFile_WhenTheBetterCopyIsNotOnDisk()
    {
        // Arrange
        _fileSystem.Setup(system => system.FileExists(_better.FilePath)).Returns(false);

        // Act
        Assert.ThrowsAsync<InvalidOperationException>(() => _subject.DeleteSupersededAsync(_planned, null));

        // Assert
        _fileSystem.Verify(system => system.DeleteFile(It.IsAny<string>()), Times.Never);
    }
}
