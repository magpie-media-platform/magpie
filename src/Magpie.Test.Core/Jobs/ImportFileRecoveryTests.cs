using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Core.Jobs;
using Magpie.Models.Enums;
using Magpie.Sdk.Services;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Jobs;

[TestFixture]
public sealed class ImportFileRecoveryTests
{
    private Mock<IFileSystem> _files = null!;
    private ImportFileRecovery _subject = null!;
    private ImportRecoveryFile _transfer;

    [SetUp]
    public void SetUp()
    {
        _files = new Mock<IFileSystem>();
        _files.Setup(files => files.GetFileSize(It.IsAny<string>())).Returns(10);
        _files.Setup(files => files.GetFileIdentity("source")).Returns("source-id");
        _files.Setup(files => files.GetFileVersion("source")).Returns("source-version");
        _files.Setup(files => files.GetFileIdentity("destination")).Returns("transfer-id");
        _files.Setup(files => files.GetFileVersion("destination")).Returns("published");
        _transfer = new ImportRecoveryFile(
            "source",
            "destination",
            ImportMode.Copy,
            10,
            SourceIdentity: "source-id",
            Identity: "transfer-id",
            SourceVersion: "source-version",
            PublishedVersion: "published");
        _subject = new ImportFileRecovery(_files.Object);
    }

    [Test]
    public async Task RestoreTransferAsync_PreservesBothFiles_WhenStagingAndDestinationBothExist()
    {
        // Arrange
        var transfer = _transfer with { PrivatePath = "staged" };
        _files.Setup(files => files.GetFileIdentity("staged")).Returns("transfer-id");
        _files.Setup(files => files.GetFileIdentity("destination")).Returns("other-id");

        // Act
        var failure = await _subject.RestoreTransferAsync(transfer, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Does.Contain("Both the staged file and the destination exist"));
            _files.Verify(files => files.DeleteFile(It.IsAny<string>()), Times.Never);
            _files.Verify(files => files.Move(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        }
    }

    [TestCase("./source")]
    [TestCase("alias/source")]
    public async Task RestoreTransferAsync_PreservesSource_WhenTheDestinationResolvesToTheSameFile(string path)
    {
        // Arrange
        var transfer = _transfer with { Destination = path, Identity = "source-id" };
        _files.Setup(files => files.GetFileIdentity(path)).Returns("source-id");
        _files.Setup(files => files.GetFileVersion(path)).Returns("published");

        // Act
        var failure = await _subject.RestoreTransferAsync(transfer, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Not.Null);
            _files.Verify(files => files.DeleteFile(It.IsAny<string>()), Times.Never);
        }
    }

    [TestCase("other-id", "published")]
    [TestCase("transfer-id", "changed")]
    public async Task RestoreTransferAsync_PreservesStaging_WhenOwnershipCannotBeConfirmed(
        string identity,
        string version)
    {
        // Arrange
        var transfer = _transfer with { PrivatePath = "staged" };
        _files.Setup(files => files.GetFileSize("destination")).Throws<FileNotFoundException>();
        _files.Setup(files => files.GetFileIdentity("staged")).Returns(identity);
        _files.Setup(files => files.GetFileVersion("staged")).Returns(version);

        // Act
        var failure = await _subject.RestoreTransferAsync(transfer, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Does.Contain("ownership of the staged file"));
            _files.Verify(files => files.DeleteFile(It.IsAny<string>()), Times.Never);
        }
    }

    [Test]
    public async Task RestoreTransferAsync_PreservesDestination_WhenSourceChangesDuringComparison()
    {
        // Arrange
        using var source = new MemoryStream(new byte[10]);
        using var destination = new MemoryStream(new byte[10]);
        _files.Setup(files => files.OpenRead("source")).Returns(source);
        _files.Setup(files => files.OpenRead("destination")).Returns(destination);
        _files.Setup(files => files.GetFileVersion("destination")).Returns("changed");
        _files.SetupSequence(files => files.GetFileVersion("source")).Returns("source-version").Returns("changed");

        // Act
        var failure = await _subject.RestoreTransferAsync(_transfer, CancellationToken.None).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Not.Null);
            _files.Verify(files => files.OpenRead("destination"), Times.Once);
            _files.Verify(files => files.DeleteFile(It.IsAny<string>()), Times.Never);
        }
    }

    [Test]
    public void TryRestoreBackup_PreservesBackup_WhenItsSizeChanged()
    {
        // Arrange
        var backup = new ImportReplacementBackup("original", "backup", 20, "backup-id", "version");
        _files.Setup(files => files.GetFileSize("original")).Throws<FileNotFoundException>();
        _files.Setup(files => files.GetFileIdentity("backup")).Returns("backup-id");
        _files.Setup(files => files.GetFileVersion("backup")).Returns("version");

        // Act
        var restored = _subject.TryRestoreBackup(backup);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(restored, Is.False);
            _files.Verify(files => files.Move(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        }
    }
}
