using System;
using System.IO;
using System.Threading.Tasks;
using System.Threading;

using Magpie.Abstractions.Repositories;
using Magpie.Core;
using Magpie.Core.Caching;
using Magpie.Core.Jobs;
using Magpie.Models.Enums;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core;

[TestFixture]
public sealed class FileSystemLongPathTests
{
    private string _root = null!;
    private MemoryCacheStore _store = null!;
    private MemoryCacheFactory _cacheFactory = null!;
    private FileSystem _subject = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "magpie-long-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _store = new MemoryCacheStore(TimeProvider.System);
        _cacheFactory = new MemoryCacheFactory(_store);
        _subject = new FileSystem(
            Mock.Of<IBlockedFileTypeRepository>(),
            Mock.Of<IMimeMappingRepository>(),
            _cacheFactory,
            NullLogger<FileSystem>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_root, recursive: true);
        _cacheFactory.Dispose();
        _store.Dispose();
    }

    [Test]
    [Platform("Win,Linux")]
    public async Task GetFileIdentity_RemainsAvailableAfterPublication_WhenTheDestinationExceedsMaxPath()
    {
        // Arrange
        var directory = Path.Combine(_root, new string('d', 100), new string('e', 100));
        Directory.CreateDirectory(directory);
        var staging = Path.Combine(directory, "payload");
        var destination = Path.Combine(directory, new string('v', 220) + ".mp4");
        await File.WriteAllTextAsync(staging, "owned import payload").ConfigureAwait(false);
        var identity = _subject.GetFileIdentity(staging);
        var version = _subject.GetFileVersion(staging);

        // Act
        _subject.Move(staging, destination);
        var destinationIdentity = _subject.GetFileIdentity(destination);
        var capacity = _subject.GetStorageCapacity(destination);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(destination, Has.Length.GreaterThan(260));
            Assert.That(identity, Is.Not.Null.And.Not.Empty);
            Assert.That(destinationIdentity, Is.EqualTo(identity));
            Assert.That(_subject.GetFileVersion(destination), Is.EqualTo(version));
            Assert.That(capacity, Is.Not.Null);
            Assert.That(capacity!.VolumeId, Is.Not.Null.And.Not.Empty);
            Assert.That(capacity.VolumeId, Is.EqualTo(_subject.GetStorageCapacity(_root)!.VolumeId));
        }
    }

    [Test]
    [Platform("Win,Linux")]
    public async Task RestoreTransferAsync_RestoresTheOwnedSource_WhenPublishedToALongPath()
    {
        // Arrange
        var source = Path.Combine(_root, "source.mkv");
        var directory = Path.Combine(_root, new string('d', 100), new string('e', 100));
        var staging = Path.Combine(directory, ".magpie-import-" + Guid.NewGuid().ToString("N"), "payload");
        var destination = Path.Combine(directory, new string('v', 220) + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(staging)!);
        await File.WriteAllTextAsync(source, "owned source").ConfigureAwait(false);
        var recovery = new ImportRecoveryFile(
            source, destination, ImportMode.Move, _subject.GetFileSize(source),
            _subject.GetFileIdentity(source), staging, SourceVersion: _subject.GetFileVersion(source));
        await _subject.TransferToOwnedPathAsync(source, staging, ImportMode.Move, identity =>
        {
            recovery = recovery with { Identity = identity };
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        recovery = recovery with { PublishedVersion = _subject.GetFileVersion(staging) };
        _subject.Move(staging, destination);

        // Act
        var failure = await new ImportFileRecovery(_subject).RestoreTransferAsync(recovery, CancellationToken.None)
            .ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.Null);
            Assert.That(await File.ReadAllTextAsync(source).ConfigureAwait(false), Is.EqualTo("owned source"));
            Assert.That(File.Exists(destination), Is.False);
        }
    }

    [Test]
    [Platform("Win")]
    public void GetFileIdentityAndCapacity_AreAvailable_WhenConfiguredWithALongUncFile()
    {
        var path = Environment.GetEnvironmentVariable("MAGPIE_TEST_UNC_FILE");
        if (string.IsNullOrEmpty(path))
        {
            Assert.Ignore("Set MAGPIE_TEST_UNC_FILE to an existing long UNC file for a read-only SMB check.");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(path, Does.StartWith(@"\\"));
            Assert.That(path, Has.Length.GreaterThan(260));
            Assert.That(_subject.GetFileIdentity(path!), Is.Not.Null.And.Not.Empty);
            Assert.That(_subject.GetFileVersion(path!), Is.Not.Null.And.Not.Empty);
            Assert.That(_subject.GetStorageCapacity(path!)?.VolumeId, Is.Not.Null.And.Not.Empty);
        }
    }

    [Test]
    public async Task ReplacementBackup_CanBeMovedAndRestored_WhenTheMediaNameNearlyFillsAComponent()
    {
        // Arrange
        var target = Path.Combine(_root, new string('v', 245) + ".mkv");
        await File.WriteAllTextAsync(target, "original media").ConfigureAwait(false);
        var backup = FileSystemPath.ReplacementBackupPath(target, Guid.NewGuid().ToString("N"));

        // Act
        _subject.Move(target, backup);
        _subject.Move(backup, target);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Path.GetDirectoryName(backup), Is.EqualTo(_root));
            Assert.That(FileSystemPath.FitsSegment(Path.GetFileName(backup)), Is.True);
            Assert.That(await File.ReadAllTextAsync(target).ConfigureAwait(false), Is.EqualTo("original media"));
            Assert.That(File.Exists(backup), Is.False);
            Assert.That(FileSystemPath.ReplacementBackupPath(target, "retry"),
                Is.Not.EqualTo(FileSystemPath.ReplacementBackupPath(target, "another-retry")));
            Assert.That(FileSystemPath.ReplacementBackupPath(target + ".other", "retry"),
                Is.Not.EqualTo(FileSystemPath.ReplacementBackupPath(target, "retry")));
        }
    }

    [TestCase(@"C:\media\folder\..\movie.mkv", @"\\?\C:\media\movie.mkv")]
    [TestCase(@"\\server\share\folder\..\movie.mkv", @"\\?\UNC\server\share\movie.mkv")]
    [TestCase(@"\\?\C:\media\movie.mkv", @"\\?\C:\media\movie.mkv")]
    [TestCase(@"\\?\UNC\server\share\movie.mkv", @"\\?\UNC\server\share\movie.mkv")]
    [Platform("Win")]
    public void ToExtendedWindowsPath_PreservesTheResolvedLocation(string path, string expected)
    {
        Assert.That(FileSystemPath.ToExtendedWindowsPath(path), Is.EqualTo(expected));
    }
}
