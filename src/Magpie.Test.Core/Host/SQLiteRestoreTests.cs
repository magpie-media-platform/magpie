using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Repositories;
using Magpie.Data;
using Magpie.Data.SQLite;
using Magpie.Models;
using Magpie.Models.Enums;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Host;

[TestFixture]
public sealed class SQLiteRestoreTests
{
    private const string OlderBackupId = "20000101_000000";

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 10, 17, 12, 0, 0, TimeSpan.Zero));

    private string _template = null!;
    private string _root = null!;
    private string _livePath = null!;
    private string _stagedPath = null!;
    private string _rollbackPath = null!;
    private string _pendingPath = null!;
    private string _appliedPath = null!;
    private string _failedPath = null!;
    private string _backupId = null!;
    private string _backupPath = null!;
    private MagpieDbContext _context = null!;
    private SQLiteDatabaseManagementProvider _subject = null!;

    private static string ConnectionString(string path)
    {
        return new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;
    }

    private static async Task<object?> ExecuteAsync(string path, string sql)
    {
        using var connection = new SqliteConnection(ConnectionString(path));
        await connection.OpenAsync().ConfigureAwait(false);
        SqliteUnicodeLower.Register(connection);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync().ConfigureAwait(false);
    }

    [OneTimeSetUp]
    public async Task CreateTemplate()
    {
        _template = Directory.CreateTempSubdirectory("sqlite restore template ").FullName;
        var path = Path.Combine(_template, "magpie.db");
        using var context = MagpieDbContextFactory.Create(ConnectionString(path), [], []);
        await context.Database.MigrateAsync().ConfigureAwait(false);
        await ExecuteAsync(path, "CREATE TABLE probe (value TEXT); INSERT INTO probe VALUES ('backup');")
            .ConfigureAwait(false);
    }

    [OneTimeTearDown]
    public void DeleteTemplate()
    {
        Directory.Delete(_template, recursive: true);
    }

    [SetUp]
    public async Task SetUp()
    {
        _root = Directory.CreateTempSubdirectory("sqlite restore #").FullName;
        _livePath = Path.Combine(_root, "magpie.db");
        _stagedPath = Path.Combine(_root, "restore-staging", "staged.db");
        _rollbackPath = Path.Combine(_root, "restore-staging", "rollback.db");
        _pendingPath = Path.Combine(_root, "restore-pending.json");
        _appliedPath = Path.Combine(_root, "restore-applied.json");
        _failedPath = Path.Combine(_root, "restore-failed.json");
        File.Copy(Path.Combine(_template, "magpie.db"), _livePath);
        _context = MagpieDbContextFactory.Create(ConnectionString(_livePath), [], []);
        _subject = new SQLiteDatabaseManagementProvider(
            _context,
            new MagpieHostEnvironment("node", false, true, _root, _root, _root, _root, DateTime.UtcNow),
            Mock.Of<ISettingsRepository>(),
            _time,
            NullLogger<SQLiteDatabaseManagementProvider>.Instance);
        _backupId = await _subject.BackupAsync(new(), default).ConfigureAwait(false);
        _backupPath = (await _subject.GetBackupFilePathAsync(_backupId, default).ConfigureAwait(false))!;
        await ExecuteAsync(_livePath, "UPDATE probe SET value = 'live';").ConfigureAwait(false);
    }

    [TearDown]
    public void TearDown()
    {
        _context.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [TestCase("DROP TABLE __EFMigrationsHistory;")]
    [TestCase("DELETE FROM __EFMigrationsHistory;")]
    [TestCase("INSERT INTO __EFMigrationsHistory VALUES ('99990101000000_unknown', '10');")]
    [TestCase("ALTER TABLE content_item RENAME COLUMN Id TO Unrelated;")]
    public async Task StageRestoreAsync_Throws_WhenTheBackupIsNotAMagpieDatabase(string damage)
    {
        // Arrange
        await ExecuteAsync(_backupPath, damage).ConfigureAwait(false);

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(_backupId, default));

        // Assert
        Assert.That(File.Exists(_pendingPath), Is.False);
    }

    [TestCase("")]
    [TestCase("corrupt")]
    public async Task StageRestoreAsync_Throws_WhenTheBackupIsNotADatabase(string content)
    {
        // Arrange
        await File.WriteAllTextAsync(_backupPath, content).ConfigureAwait(false);

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(_backupId, default));

        // Assert
        Assert.That(File.Exists(_pendingPath), Is.False);
    }

    [TestCase("-wal")]
    [TestCase("-journal")]
    public async Task StageRestoreAsync_Throws_WhenTheBackupHasUnsavedChanges(string suffix)
    {
        // Arrange
        await File.WriteAllTextAsync(_backupPath + suffix, "unsaved").ConfigureAwait(false);

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(_backupId, default));

        // Assert
        Assert.That(File.Exists(_pendingPath), Is.False);
    }

    [Test]
    public async Task StageRestoreAsync_KeepsTheEarlierRequest_WhenTheNextBackupIsUnusable()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(_root, "backups", $"{OlderBackupId}.db"), string.Empty)
            .ConfigureAwait(false);

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(OlderBackupId, default));

        // Assert
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.True);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("backup"));
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_ReplacesTheDatabase_WhenARestoreIsPending()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.True);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("backup"));
            Assert.That(File.Exists(_appliedPath), Is.True);
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(File.Exists(_stagedPath), Is.False);
            Assert.That(File.Exists(_rollbackPath), Is.False);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_RestoresADatabaseThatCanBeMigrated_WhenTheBackupIsOlder()
    {
        // Arrange
        var path = Path.Combine(_root, "backups", $"{OlderBackupId}.db");
        using (var older = MagpieDbContextFactory.Create(ConnectionString(path), [], []))
        {
            var migration = older.Database.GetMigrations().ElementAt(1);
            await older.GetService<IMigrator>().MigrateAsync(migration).ConfigureAwait(false);
        }

        await _subject.StageRestoreAsync(OlderBackupId, default).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        await _context.Database.MigrateAsync().ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.True);
            Assert.That(await _context.Database.GetPendingMigrationsAsync().ConfigureAwait(false), Is.Empty);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_FinishesTheRestore_WhenAnEarlierResultIsUnreadable()
    {
        // Arrange
        await File.WriteAllTextAsync(_appliedPath, "{}").ConfigureAwait(false);
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["attempt"] = 1;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        Assert.That(applied, Is.True);
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_ReturnsFalse_WhenNoRestoreIsPending()
    {
        // Arrange
        Directory.CreateDirectory(Path.GetDirectoryName(_stagedPath)!);
        await File.WriteAllTextAsync(_stagedPath, "leftover").ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("live"));
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_FinishesTheRestore_WhenTheOriginalIsCorruptAndTheSwapWasInterrupted()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        await File.WriteAllTextAsync(_livePath, "corrupt").ConfigureAwait(false);
        await File.WriteAllTextAsync(_rollbackPath, "corrupt").ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.True);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("backup"));
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_FinishesTheRestore_WhenInterruptedAfterTheSwap()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        File.Copy(_livePath, _rollbackPath);
        File.Copy(_stagedPath, _livePath, overwrite: true);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["swapCommitted"] = true;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.True);
            Assert.That(File.Exists(_appliedPath), Is.True);
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_KeepsLaterWrites_WhenTheRestoreWasAlreadyRecorded()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var pending = await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false);
        await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);
        await ExecuteAsync(_livePath, "UPDATE probe SET value = 'later';").ConfigureAwait(false);
        await File.WriteAllTextAsync(_pendingPath, pending).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("later"));
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_KeepsTheDatabase_WhenTheStagedCopyChanged()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        await ExecuteAsync(_stagedPath, "UPDATE probe SET value = 'changed';").ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("live"));
            Assert.That(File.Exists(_failedPath), Is.True);
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_RestoresTheOriginal_WhenTheSwappedDatabaseIsCorrupt()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        File.Copy(_livePath, _rollbackPath);
        await File.WriteAllTextAsync(_livePath, "corrupt").ConfigureAwait(false);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["swapCommitted"] = true;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("live"));
            Assert.That(File.Exists(_failedPath), Is.True);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_RestoresTheOriginalWithItsWal_WhenTheSwappedDatabaseIsCorrupt()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        using (var connection = new SqliteConnection(ConnectionString(_livePath)))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;
                UPDATE probe SET value = 'in the WAL';
                """;
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            using var database = File.Open(_livePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var wal = File.Open(_livePath + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var savedDatabase = File.Create(_rollbackPath);
            using var savedWal = File.Create(_rollbackPath + "-wal");
            await database.CopyToAsync(savedDatabase).ConfigureAwait(false);
            await wal.CopyToAsync(savedWal).ConfigureAwait(false);
        }

        await File.WriteAllTextAsync(_livePath, "corrupt").ConfigureAwait(false);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["swapCommitted"] = true;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);

        // Act
        await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        Assert.That(
            await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
            Is.EqualTo("in the WAL"));
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_KeepsBothCopies_WhenNeitherCanBeUsed()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        await File.WriteAllTextAsync(_livePath, "corrupt live").ConfigureAwait(false);
        await File.WriteAllTextAsync(_rollbackPath, "corrupt original").ConfigureAwait(false);
        await File.WriteAllTextAsync(_stagedPath, "corrupt backup").ConfigureAwait(false);

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.ApplyPendingRestoreAsync(default));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                await File.ReadAllTextAsync(_livePath).ConfigureAwait(false),
                Is.EqualTo("corrupt live"));
            Assert.That(
                await File.ReadAllTextAsync(_rollbackPath).ConfigureAwait(false),
                Is.EqualTo("corrupt original"));
            Assert.That(File.Exists(_pendingPath), Is.True);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_KeepsTheDatabase_WhenTheAttemptsAreUsedUp()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["attempt"] = 3;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("live"));
            Assert.That(File.Exists(_failedPath), Is.True);
        }
    }

    [TestCase("{")]
    [TestCase("{}")]
    public async Task ApplyPendingRestoreAsync_KeepsTheDatabase_WhenTheMarkerIsUnreadable(string content)
    {
        // Arrange
        await File.WriteAllTextAsync(_pendingPath, content).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(
                await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
                Is.EqualTo("live"));
            Assert.That(File.Exists(_failedPath), Is.True);
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_Throws_WhenTheMarkerIsUnreadableAndTheSwapMayHaveStarted()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        File.Copy(_livePath, _rollbackPath);
        await File.WriteAllTextAsync(_pendingPath, "{").ConfigureAwait(false);

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.ApplyPendingRestoreAsync(default));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(_stagedPath), Is.True);
            Assert.That(File.Exists(_rollbackPath), Is.True);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_Throws_WhenTheResultIsUnreadableAfterAnInterruption()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        File.Copy(_livePath, _rollbackPath);
        await File.WriteAllTextAsync(_appliedPath, "{").ConfigureAwait(false);

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.ApplyPendingRestoreAsync(default));

        // Assert
        Assert.That(
            await ExecuteAsync(_livePath, "SELECT value FROM probe").ConfigureAwait(false),
            Is.EqualTo("live"));
    }

    [Test]
    public async Task GetBackupFilePathAsync_Throws_WhenTwoBackupsShareAnId()
    {
        // Arrange
        File.Copy(_backupPath, Path.Combine(_root, "backups", $"{_backupId}__Other.db"));

        // Act
        var exception = Assert.ThrowsAsync<MagpieException>(
            () => _subject.GetBackupFilePathAsync(_backupId, default));

        // Assert
        Assert.That(exception!.Message, Does.Contain("Multiple SQLite backup files"));
    }

    [Test]
    public async Task ListBackupsAsync_ListsADamagedBackup_WhenItsMetadataIsReadable()
    {
        // Arrange
        await File.WriteAllTextAsync(_backupPath, "corrupt").ConfigureAwait(false);

        // Act
        var backups = await _subject.ListBackupsAsync(default).ConfigureAwait(false);

        // Assert
        Assert.That(backups.Select(backup => backup.Id), Is.EqualTo([_backupId]));
    }

    [Test]
    public async Task ListBackupsAsync_ListsTheBackupAsManual_WhenItsMetadataIsMissing()
    {
        // Arrange
        File.Delete(_backupPath + ".metadata.json");

        // Act
        var backups = await _subject.ListBackupsAsync(default).ConfigureAwait(false);

        // Assert
        Assert.That(backups.Single().Kind, Is.EqualTo(BackupKind.Manual));
    }

    [Test]
    public async Task ListBackupsAsync_SkipsTheFile_WhenItIsNotAMagpieBackup()
    {
        // Arrange
        await ExecuteAsync(
            Path.Combine(_root, "backups", $"{OlderBackupId}.db"),
            "CREATE TABLE unrelated (id INTEGER);").ConfigureAwait(false);

        // Act
        var backups = await _subject.ListBackupsAsync(default).ConfigureAwait(false);

        // Assert
        Assert.That(backups.Select(backup => backup.Id), Is.EqualTo([_backupId]));
    }
}
