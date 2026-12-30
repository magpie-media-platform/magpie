using System;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Repositories;
using Magpie.App.Hosting;
using Magpie.Data;
using Magpie.Data.SQLite;
using Magpie.Models;
using Magpie.Models.Enums;

using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Moq;

using NUnit.Framework;

namespace Magpie.Test.Core.Host;

[TestFixture]
public sealed class SQLiteRestoreTests
{
    private const string RemoveAuditData = """
        ALTER TABLE system_audit DROP COLUMN Data;
        DELETE FROM __EFMigrationsHistory WHERE MigrationId GLOB '*_audit_record_data';
        """;

    private readonly SqliteConnectionStringBuilder _file = new() { Pooling = false };
    private DbContext _live = null!;
    private DbContext _snapshot = null!;
    private IQueryable<string> _probe = null!;
    private WebApplicationBuilder _builder = null!;
    private WebApplicationBuilder _restart = null!;
    private DirectoryInfo _template = null!;
    private string _templateBackup = null!;
    private DirectoryInfo _directory = null!;
    private MagpieDbContext _context = null!;
    private SQLiteDatabaseManagementProvider _subject = null!;
    private string _backupId = null!;
    private string _backupPath = null!;
    private string _livePath = null!;
    private string _pendingPath = null!;
    private string _stagingDirectory = null!;
    private string _appliedPath = null!;
    private string _failedPath = null!;
    private string _connectionString = null!;
    private MagpieHostEnvironment _hostEnvironment = null!;
    private ISettingsRepository _settings = null!;
    private NullLogger<SQLiteDatabaseManagementProvider> _logger = null!;

    [OneTimeSetUp]
    public async Task CreateTemplate()
    {
        _template = Directory.CreateTempSubdirectory("sqlite restore template ");
        var root = _template.FullName;
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "magpie.db"),
            Pooling = false
        };
        using var context = MagpieDbContextFactory.Create(options.ConnectionString, [], []);
        await context.Database.MigrateAsync().ConfigureAwait(false);
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TABLE probe (value TEXT); INSERT INTO probe VALUES ('backup');")
            .ConfigureAwait(false);

        var host = new MagpieHostEnvironment("node-a", false, true, root, root, root, root, DateTime.UtcNow);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 17, 12, 0, 0, TimeSpan.Zero));
        var provider = new SQLiteDatabaseManagementProvider(
            context,
            host,
            Mock.Of<ISettingsRepository>(),
            clock,
            NullLogger<SQLiteDatabaseManagementProvider>.Instance);
        _backupId = await provider.BackupAsync(new(), default).ConfigureAwait(false);
        _templateBackup = (await provider.GetBackupFilePathAsync(_backupId, default).ConfigureAwait(false))!;
        await context.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'live';").ConfigureAwait(false);
    }

    [OneTimeTearDown]
    public void DisposeTemplate()
    {
        _template.Delete(recursive: true);
    }

    [SetUp]
    public async Task SetUp()
    {
        _directory = Directory.CreateTempSubdirectory("sqlite restore #");
        _livePath = Path.Combine(_directory.FullName, "magpie.db");
        var backups = _directory.CreateSubdirectory("backups");
        _backupPath = Path.Combine(backups.FullName, Path.GetFileName(_templateBackup));
        File.Copy(Path.Combine(_template.FullName, "magpie.db"), _livePath);
        File.Copy(_templateBackup, _backupPath);
        File.Copy(_templateBackup + ".metadata.json", _backupPath + ".metadata.json");
        _pendingPath = Path.Combine(_directory.FullName, "restore-pending.json");
        _stagingDirectory = Path.Combine(_directory.FullName, "restore-staging");
        _appliedPath = Path.Combine(_directory.FullName, "restore-applied.json");
        _failedPath = Path.Combine(_directory.FullName, "restore-failed.json");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _livePath,
            Pooling = false
        }.ConnectionString;
        _context = MagpieDbContextFactory.Create(_connectionString, [], []);
        _hostEnvironment = new MagpieHostEnvironment(
            "node-a",
            IsClustered: false,
            IsSupervised: true,
            SystemRoot: _directory.FullName,
            ExtensionsRoot: _directory.FullName,
            ConfigRoot: _directory.FullName,
            DataRoot: _directory.FullName,
            StartedAt: DateTime.UtcNow);
        _settings = Mock.Of<ISettingsRepository>();
        _logger = NullLogger<SQLiteDatabaseManagementProvider>.Instance;
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 17, 12, 0, 0, TimeSpan.Zero));
        _subject = new SQLiteDatabaseManagementProvider(_context, _hostEnvironment, _settings, clock, _logger);

        _live = new DbContext(new DbContextOptionsBuilder().UseSqlite(_connectionString).Options);
        _snapshot = new DbContext(new DbContextOptionsBuilder().UseSqlite("Data Source=;Pooling=False").Options);
        foreach (var database in new[] { _live, _snapshot })
        {
            var connection = (SqliteConnection)database.Database.GetDbConnection();
            connection.StateChange += (_, change) =>
            {
                if (change.CurrentState == ConnectionState.Open)
                {
                    SqliteUnicodeLower.Register(connection);
                }
            };
        }

        _probe = _live.Database.SqlQueryRaw<string>("SELECT value AS Value FROM probe");

        var test = TestContext.CurrentContext.Test;
        if (test.AllPropertyValues("HostStarts").FirstOrDefault() is int starts)
        {
            for (var i = 0; i < starts; i++)
            {
                var options = new WebApplicationOptions { ContentRootPath = _directory.FullName };
                var builder = WebApplication.CreateBuilder(options);
                builder.Configuration["Logging:LogLevel:Default"] = "None";
                builder.Configuration["Magpie:Database:Provider"] = "sqlite";
                builder.Configuration["Magpie:Database:ConnectionString"] = _connectionString;
                builder.Configuration["Magpie:Data:Path"] = _directory.FullName;
                builder.AddMagpieCli();
                builder.Services.AddMagpieAuthenticationScheme();
                builder.AddMagpieSystem(new HostStatusInfo { Mode = HostMode.Default });
                if (i == 0)
                {
                    _builder = builder;
                }
                else
                {
                    _restart = builder;
                }
            }
        }

        if (test.AllPropertyValues("LegacyRestore").FirstOrDefault() is not string candidate)
        {
            return;
        }

        if (candidate == "from case")
        {
            candidate = (string)test.Arguments[0]!;
        }

        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var staged = Path.Combine(_stagingDirectory, "staged.db");
        _file.DataSource = staged;
        _snapshot.Database.SetConnectionString(_file.ConnectionString);
        if (candidate == "empty")
        {
            File.WriteAllBytes(staged, []);
        }
        else if (candidate == "before audit data")
        {
            await _snapshot.Database.ExecuteSqlRawAsync(RemoveAuditData).ConfigureAwait(false);
        }
        else if (candidate == "unrelated")
        {
            File.Delete(staged);
            await _snapshot.Database.ExecuteSqlRawAsync("""
                PRAGMA journal_mode = WAL;
                CREATE TABLE probe (value TEXT);
                INSERT INTO probe VALUES ('unrelated');
                """).ConfigureAwait(false);
        }

        File.Move(_livePath, Path.Combine(_stagingDirectory, "rollback.db"));
        File.Copy(staged, _livePath);

        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!.AsObject();
        pending.Remove("requestId");
        pending.Remove("snapshotHash");
        pending["swapCommitted"] = true;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        var appliedRecord = new JsonObject
        {
            ["backupId"] = _backupId,
            ["appliedAtUtc"] = pending["requestedAtUtc"]!.DeepClone()
        };
        await File.WriteAllTextAsync(_appliedPath, appliedRecord.ToJsonString()).ConfigureAwait(false);
    }

    [TearDown]
    public void TearDown()
    {
        _live.Dispose();
        _snapshot.Dispose();
        _context.Dispose();
        _directory.Delete(recursive: true);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task BackupOperations_RejectAmbiguousIdsWithoutTouchingEitherFile(bool named, bool visible)
    {
        // Arrange
        var filename = named ? $"{_backupId}__Other.db" : $"{_backupId}.db";
        var other = Path.Combine(_directory.FullName, "backups", filename);
        if (visible)
        {
            File.Copy(_livePath, other);
        }
        else
        {
            _file.DataSource = other;
            _snapshot.Database.SetConnectionString(_file.ConnectionString);
            await _snapshot.Database.ExecuteSqlRawAsync("CREATE TABLE unrelated (id INTEGER);").ConfigureAwait(false);
        }

        var original = await File.ReadAllBytesAsync(_backupPath).ConfigureAwait(false);
        var otherBytes = await File.ReadAllBytesAsync(other).ConfigureAwait(false);

        // Act
        var listed = await _subject.ListBackupsAsync(default).ConfigureAwait(false);
        var lookup = Assert.ThrowsAsync<MagpieException>(() => _subject.GetBackupFilePathAsync(_backupId, default));
        var stage = Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(_backupId, default));
        var delete = Assert.ThrowsAsync<MagpieException>(() => _subject.DeleteBackupAsync(_backupId, default));

        var fresh = await _subject.BackupAsync(new(), default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(listed.Count(b => b.Id == _backupId), Is.EqualTo(visible ? 2 : 1));
            var message = lookup!.Message;
            Assert.That(message, Does.Contain("Multiple SQLite backup files"));
            Assert.That(stage!.Message, Is.EqualTo(message));
            Assert.That(delete!.Message, Is.EqualTo(message));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(await File.ReadAllBytesAsync(_backupPath).ConfigureAwait(false), Is.EqualTo(original));
            Assert.That(await File.ReadAllBytesAsync(other).ConfigureAwait(false), Is.EqualTo(otherBytes));
            Assert.That(File.Exists(_backupPath + ".metadata.json"), Is.True);
            Assert.That(fresh, Is.Not.EqualTo(_backupId));
            Assert.That(await _subject.GetBackupFilePathAsync(fresh, default).ConfigureAwait(false), Is.Not.Null);
        }
    }

    [TestCase(BackupKind.Scheduled, "empty")]
    [TestCase(BackupKind.Scheduled, "corrupt")]
    [TestCase(BackupKind.Scheduled, "missing history")]
    [TestCase(BackupKind.Manual, "empty")]
    public async Task ListBackupsAsync_KeepsDamagedTrackedBackupsManageable(BackupKind kind, string damage)
    {
        // Arrange
        var id = await _subject.BackupAsync(new() { Kind = kind }, default).ConfigureAwait(false);
        var path = (await _subject.GetBackupFilePathAsync(id, default).ConfigureAwait(false))!;
        var original = (await _subject.ListBackupsAsync(default).ConfigureAwait(false)).Single(b => b.Id == id);
        if (damage == "missing history")
        {
            _file.DataSource = path;
            _snapshot.Database.SetConnectionString(_file.ConnectionString);
            await _snapshot.Database.ExecuteSqlRawAsync("DROP TABLE __EFMigrationsHistory;").ConfigureAwait(false);
        }
        else
        {
            await File.WriteAllTextAsync(path, damage == "empty" ? string.Empty : "corrupt").ConfigureAwait(false);
        }

        // Act
        var listed = (await _subject.ListBackupsAsync(default).ConfigureAwait(false)).Single(b => b.Id == id);

        // Assert
        Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(id, default));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(listed.Kind, Is.EqualTo(kind));
            Assert.That(listed.CreatedAt, Is.EqualTo(original.CreatedAt));
            Assert.That(listed.SizeBytes, Is.EqualTo(new FileInfo(path).Length));
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(await _subject.DeleteBackupAsync(id, default).ConfigureAwait(false), Is.True);
            Assert.That(File.Exists(path), Is.False);
            Assert.That(File.Exists(path + ".metadata.json"), Is.False);
            Assert.That(File.Exists(_backupPath), Is.True);
        }
    }

    [TestCase("missing")]
    [TestCase("invalid")]
    [TestCase("mismatched")]
    public async Task ListBackupsAsync_TreatsUntrackedHistoricalBackupsAsManual(string metadata)
    {
        // Arrange
        await _live.Database.ExecuteSqlRawAsync(
            "INSERT INTO __EFMigrationsHistory VALUES ('20260820185956_audit_job_execution_id', '10');")
            .ConfigureAwait(false);
        var id = await _subject.BackupAsync(new() { Kind = BackupKind.Scheduled }, default).ConfigureAwait(false);
        var path = (await _subject.GetBackupFilePathAsync(id, default).ConfigureAwait(false))!;
        var sidecar = path + ".metadata.json";
        if (metadata == "missing")
        {
            File.Delete(sidecar);
        }
        else if (metadata == "invalid")
        {
            await File.WriteAllTextAsync(sidecar, "invalid").ConfigureAwait(false);
        }
        else if (metadata == "mismatched")
        {
            var record = JsonNode.Parse(await File.ReadAllTextAsync(sidecar).ConfigureAwait(false))!;
            record["backupId"] = _backupId;
            await File.WriteAllTextAsync(sidecar, record.ToJsonString()).ConfigureAwait(false);
        }

        // Act
        var listed = (await _subject.ListBackupsAsync(default).ConfigureAwait(false)).Single(b => b.Id == id);

        // Assert
        Assert.That(listed.Kind, Is.EqualTo(BackupKind.Manual));
    }

    [Test]
    public async Task ListBackupsAsync_KeepsScheduledBackupsWithRetiredMigrationsAvailableForRetention()
    {
        // Arrange
        await _live.Database.ExecuteSqlRawAsync(
            "INSERT INTO __EFMigrationsHistory VALUES ('20260820185956_audit_job_execution_id', '10');")
            .ConfigureAwait(false);
        var id = await _subject.BackupAsync(new() { Kind = BackupKind.Scheduled }, default).ConfigureAwait(false);

        // Act
        var backups = await _subject.ListBackupsAsync(default).ConfigureAwait(false);

        var scheduled = backups.Single(backup => backup.Id == id);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(scheduled.Kind, Is.EqualTo(BackupKind.Scheduled));
            Assert.That(scheduled.SizeBytes, Is.Positive);
            Assert.That(await _subject.DeleteBackupAsync(id, default).ConfigureAwait(false), Is.True);
            Assert.That(await _subject.GetBackupFilePathAsync(id, default).ConfigureAwait(false), Is.Null);
        }
    }

    [TestCase("zero bytes")]
    [TestCase("unrelated")]
    [TestCase("missing history", false, "DROP TABLE __EFMigrationsHistory;")]
    [TestCase("empty history", false, "DELETE FROM __EFMigrationsHistory;")]
    [TestCase("missing initial migration", true,
        "DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '%_Initial';")]
    [TestCase("audit history missing but column present", true,
        "DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '%_audit_record_data';")]
    [TestCase("audit column missing but history present", true, "ALTER TABLE system_audit DROP COLUMN Data;")]
    [TestCase("missing intermediate migration", true,
        "DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '%_clustering';")]
    [TestCase("pending migration fails", true)]
    [TestCase("malformed historical schema", true,
        RemoveAuditData + "ALTER TABLE indexer_releaseSource RENAME COLUMN IndexerConnectionId TO BadId;")]
    [TestCase("unknown migration", true,
        "INSERT INTO __EFMigrationsHistory VALUES ('29990101000000_future', '10.0.0');")]
    [TestCase("unsupported initial schema", true)]
    [TestCase("incompatible column", true, "ALTER TABLE content_item RENAME COLUMN Id TO Unrelated;")]
    [TestCase("lookalike")]
    [TestCase("history only")]
    [TestCase("corrupt")]
    public async Task StageRestoreAsync_RejectsAnUnusableBackup(
        string damage,
        bool keepInInventory = false,
        string? sql = null)
    {
        // Arrange
        var invalidPath = Path.Combine(_directory.FullName, "backups", "20000101_000000.db");
        _file.DataSource = invalidPath;
        _snapshot.Database.SetConnectionString(_file.ConnectionString);
        switch (damage)
        {
            case "zero bytes":
                File.WriteAllBytes(invalidPath, []);
                break;
            case "unrelated":
                await _snapshot.Database.ExecuteSqlRawAsync(
                    "CREATE TABLE unrelated (id INTEGER);")
                    .ConfigureAwait(false);
                break;
            case "pending migration fails":
                var second = _context.Database.GetMigrations().ElementAt(1);
                await _snapshot.Database.ExecuteSqlRawAsync(
                    _context.GetService<IMigrator>().GenerateScript(toMigration: second)
                        .Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal))
                    .ConfigureAwait(false);
                await _snapshot.Database.ExecuteSqlRawAsync(
                    "CREATE INDEX IX_auth_refreshToken_AccessTokenJti ON auth_user(Username);")
                    .ConfigureAwait(false);
                break;
            case "unsupported initial schema":
                var initial = _context.Database.GetMigrations().First();
                await _snapshot.Database.ExecuteSqlRawAsync(
                    _context.GetService<IMigrator>().GenerateScript(toMigration: initial)
                        .Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal))
                    .ConfigureAwait(false);
                break;
            case "lookalike":
                await _snapshot.Database.ExecuteSqlRawAsync("""
                    CREATE TABLE auth_user (unrelated TEXT);
                    CREATE TABLE content_hierarchyItem (unrelated TEXT);
                    CREATE TABLE extension_extension (unrelated TEXT);
                    """).ConfigureAwait(false);
                goto case "history only";
            case "history only":
                await _snapshot.Database.ExecuteSqlAsync($"""
                    CREATE TABLE __EFMigrationsHistory (MigrationId TEXT, ProductVersion TEXT);
                    INSERT INTO __EFMigrationsHistory VALUES ({_context.Database.GetMigrations().First()}, '10.0.0');
                    """).ConfigureAwait(false);
                break;
            case "corrupt":
                await File.WriteAllTextAsync(invalidPath, "not a database").ConfigureAwait(false);
                break;
            default:
                File.Copy(_backupPath, invalidPath);
                await _snapshot.Database.ExecuteSqlRawAsync(sql!).ConfigureAwait(false);
                break;
        }

        var files = Directory.GetFiles(Path.GetDirectoryName(invalidPath)!);
        var backups = await _subject.ListBackupsAsync(default).ConfigureAwait(false);
        string[] expectedIds = keepInInventory ? [_backupId, "20000101_000000"] : [_backupId];
        Assert.That(backups.Select(backup => backup.Id), Is.EquivalentTo(expectedIds));

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync("20000101_000000", default));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.GetFiles(Path.GetDirectoryName(invalidPath)!), Is.EquivalentTo(files));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.False);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(File.Exists(_appliedPath), Is.False);
        }
    }

    [Test]
    public async Task StageRestoreAsync_PreservesValidatedSnapshot_WhenAnOverlappingRequestIsInvalid()
    {
        // Arrange
        File.WriteAllBytes(Path.Combine(_directory.FullName, "backups", "20000101_000000.db"), []);
        using var context = MagpieDbContextFactory.Create(_connectionString, [], []);
        var clock = new Mock<TimeProvider>();
        clock.Setup(provider => provider.GetUtcNow()).Returns(() =>
        {
            Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync("20000101_000000", default));
            return DateTimeOffset.UtcNow;
        });
        var first = new SQLiteDatabaseManagementProvider(
            context, _hostEnvironment, _settings, clock.Object, _logger);

        // Act
        var staged = await first.StageRestoreAsync(_backupId, default).ConfigureAwait(false);

        clock.Verify(provider => provider.GetUtcNow(), Times.Once);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(staged, Is.True);
            Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.True);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
        }
    }

    [Test]
    public async Task StageRestoreAsync_PublishesACompleteSnapshot_WhenTwoValidRequestsOverlap()
    {
        // Arrange
        const string secondId = "20000101_000000";
        var secondPath = Path.Combine(_directory.FullName, "backups", secondId + ".db");
        File.Copy(_backupPath, secondPath);
        _file.DataSource = secondPath;
        _snapshot.Database.SetConnectionString(_file.ConnectionString);
        await _snapshot.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'second';").ConfigureAwait(false);
        using var firstContext = MagpieDbContextFactory.Create(_connectionString, [], []);
        using var secondContext = MagpieDbContextFactory.Create(_connectionString, [], []);
        using var oldTemp = File.Open(_pendingPath + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var publishing = new Barrier(2);
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new Mock<TimeProvider>();
        clock.Setup(provider => provider.GetUtcNow()).Returns(() =>
        {
            firstReady.TrySetResult();
            if (!publishing.SignalAndWait(TimeSpan.FromMinutes(1)))
            {
                throw new TimeoutException("The second request never reached publication.");
            }

            return DateTimeOffset.UtcNow;
        });
        var first = new SQLiteDatabaseManagementProvider(
            firstContext, _hostEnvironment, _settings, clock.Object, _logger);
        var second = new SQLiteDatabaseManagementProvider(
            secondContext, _hostEnvironment, _settings, clock.Object, _logger);

        // Act
        var firstTask = Task.Run(() => first.StageRestoreAsync(_backupId, default));
        await firstReady.Task.WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
        var secondTask = Task.Run(() => second.StageRestoreAsync(secondId, default));
        var results = await Task.WhenAll(firstTask, secondTask).ConfigureAwait(false);

        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        var publishedId = pending["backupId"]!.GetValue<string>();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(results, Is.All.True);
            Assert.That(publishedId, Is.AnyOf(_backupId, secondId));
            var publishedPath = pending["stagedFilePath"]!.GetValue<string>();
            Assert.That(Directory.GetFiles(_stagingDirectory), Is.EqualTo([publishedPath]));
            Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.True);
            Assert.That(
                await _probe.SingleAsync().ConfigureAwait(false),
                Is.EqualTo(publishedId == secondId ? "second" : "backup"));
        }
    }

    [Test]
    public async Task StageRestoreAsync_DoesNotReuseASupersededPath_WhenAnEarlierRequestCanStillDeleteIt()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        using var firstContext = MagpieDbContextFactory.Create(_connectionString, [], []);
        using var lastContext = MagpieDbContextFactory.Create(_connectionString, [], []);
        using var publishFirst = new ManualResetEventSlim();
        using var publishLast = new ManualResetEventSlim();
        var firstReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromMinutes(1);

        var firstClock = new Mock<TimeProvider>();
        var lastClock = new Mock<TimeProvider>();
        var requests = new[] { (firstClock, firstReady, publishFirst), (lastClock, lastReady, publishLast) };
        foreach (var (clock, ready, publish) in requests)
        {
            clock.Setup(provider => provider.GetUtcNow()).Returns(() =>
            {
                ready.SetResult();
                if (!publish.Wait(timeout))
                {
                    throw new TimeoutException("Timed out waiting to publish a restore.");
                }

                return DateTimeOffset.UtcNow;
            });
        }

        var first = new SQLiteDatabaseManagementProvider(
            firstContext, _hostEnvironment, _settings, firstClock.Object, _logger);
        var last = new SQLiteDatabaseManagementProvider(
            lastContext, _hostEnvironment, _settings, lastClock.Object, _logger);

        // Act
        var firstTask = Task.Run(() => first.StageRestoreAsync(_backupId, default));
        await firstReady.Task.WaitAsync(timeout).ConfigureAwait(false);

        // The middle request removes the old file while the first request still expects to remove it.
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var lastTask = Task.Run(() => last.StageRestoreAsync(_backupId, default));
        await lastReady.Task.WaitAsync(timeout).ConfigureAwait(false);
        publishFirst.Set();
        var firstAccepted = await firstTask.ConfigureAwait(false);
        publishLast.Set();
        var lastAccepted = await lastTask.ConfigureAwait(false);

        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstAccepted, Is.True);
            Assert.That(lastAccepted, Is.True);
            var publishedPath = pending["stagedFilePath"]!.GetValue<string>();
            Assert.That(Directory.GetFiles(_stagingDirectory), Is.EqualTo([publishedPath]));
            Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.True);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
        }
    }

    [TestCase("-wal")]
    [TestCase("-shm")]
    [TestCase("-journal")]
    public async Task StageRestoreAsync_IsolatesNewSnapshotFromOrphanedSidecar(string suffix)
    {
        // Arrange
        Directory.CreateDirectory(_stagingDirectory);
        File.WriteAllBytes(Path.Combine(_stagingDirectory, "staged.db" + suffix), [1, 2, 3]);

        // Act
        Assert.That(await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false), Is.True);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        var staged = pending["stagedFilePath"]!.GetValue<string>();

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(staged + suffix), Is.False);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
        }

        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.True);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [Test]
    public async Task StageRestoreAsync_KeepsOnlyThePublishedSnapshot()
    {
        // Arrange
        for (var i = 0; i < 3; i++)
        {
            // Act
            await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
            var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
            var published = pending["stagedFilePath"]!.GetValue<string>();

            // Assert
            Assert.That(Directory.GetFiles(_stagingDirectory), Is.EqualTo([published]));
        }

        Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.True);
    }

    [Test]
    public async Task StageRestoreAsync_NeverDeletesFilesOutsideStaging_WhenSupersedingAPendingRequest()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["stagedFilePath"] = _livePath;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);

        // Act
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);

        // Assert
        Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
    }

    [Test]
    public async Task StageRestoreAsync_AcceptsIntermediateMigrationSnapshots()
    {
        // Arrange
        var path = Path.Combine(_directory.FullName, "backups", "20000101_000000.db");
        foreach (var target in _context.Database.GetMigrations().Skip(2).SkipLast(1))
        {
            File.Delete(path);
            _file.DataSource = path;
            _snapshot.Database.SetConnectionString(_file.ConnectionString);
            await _snapshot.Database.ExecuteSqlRawAsync(
                _context.GetService<IMigrator>().GenerateScript(toMigration: target)
                    .Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal))
                .ConfigureAwait(false);

            // Act
            var staged = await _subject.StageRestoreAsync("20000101_000000", default).ConfigureAwait(false);

            // Assert
            Assert.That(staged, Is.True);
        }
    }

    [TestCase(false, false, 0)]
    [TestCase(false, false, 1)]
    [TestCase(true, false, 1)]
    [TestCase(true, true, 1)]
    [TestCase(true, false, 3)]
    public async Task ApplyPendingRestoreAsync_PreservesLiveData_WhenRestoreIsEmpty(
        bool swapped,
        bool swapCommitted,
        int attempt)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        File.WriteAllBytes(Path.Combine(_stagingDirectory, "staged.db"), []);
        if (swapped)
        {
            File.Move(_livePath, Path.Combine(_stagingDirectory, "rollback.db"));
            File.WriteAllBytes(_livePath, []);
        }

        var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        marker["swapCommitted"] = swapCommitted;
        marker["attempt"] = attempt;
        await File.WriteAllTextAsync(_pendingPath, marker.ToJsonString()).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(File.Exists(_appliedPath), Is.False);
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [Property("LegacyRestore", "from case")]
    [TestCase("empty", false, "live")]
    [TestCase("unrelated", false, "live")]
    [TestCase("unrelated", false, "live", true)]
    [TestCase("valid", false, "backup")]
    [TestCase("valid", true, "newer")]
    [TestCase("before audit data", true, "newer")]
    public async Task ApplyPendingRestoreAsync_RecoversOnlyUnchangedInvalidLegacyRestores(
        string candidate,
        bool newerWrites,
        string expected,
        bool emptyWal = false)
    {
        // Arrange
        if (candidate == "before audit data")
        {
            using var restored = MagpieDbContextFactory.Create(_connectionString, [], []);
            await restored.Database.MigrateAsync().ConfigureAwait(false);
        }

        if (newerWrites)
        {
            await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
        }

        if (emptyWal)
        {
            File.WriteAllBytes(_livePath + "-wal", []);
        }

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        var recovered = expected == "live";

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo(expected));
            Assert.That(File.Exists(_appliedPath), Is.EqualTo(!recovered));
            Assert.That(File.Exists(_failedPath), Is.EqualTo(recovered));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [Property("LegacyRestore", "unrelated")]
    [TestCase("missing snapshot")]
    [TestCase("newer database")]
    [TestCase("initialized after restore")]
    [TestCase("initialized with missing snapshot")]
    [TestCase("newer WAL")]
    public async Task ApplyPendingRestoreAsync_PreservesAmbiguousLegacyRestoreAcrossRestarts(string scenario)
    {
        // Arrange
        var stagedPath = Path.Combine(_stagingDirectory, "staged.db");
        var rollbackPath = Path.Combine(_stagingDirectory, "rollback.db");
        var original = await File.ReadAllBytesAsync(rollbackPath).ConfigureAwait(false);

        using var writer = new SqliteConnection(_connectionString);
        switch (scenario)
        {
            case "missing snapshot":
                File.Delete(stagedPath);
                break;
            case "newer database":
                await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
                break;
            case "initialized with missing snapshot":
                File.Delete(stagedPath);
                goto case "initialized after restore";
            case "initialized after restore":
                using (var restored = MagpieDbContextFactory.Create(_connectionString, [], []))
                {
                    await restored.Database.MigrateAsync().ConfigureAwait(false);
                    Assert.That(await restored.Database.GetPendingMigrationsAsync().ConfigureAwait(false), Is.Empty);
                }

                await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
                break;
            case "newer WAL":
                await writer.OpenAsync().ConfigureAwait(false);
                using (var command = writer.CreateCommand())
                {
                    command.CommandText = "UPDATE probe SET value = 'newer';";
                    await command.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                Assert.That(new FileInfo(_livePath + "-wal").Length, Is.Positive);
                break;
        }

        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            Assert.ThrowsAsync<MagpieException>(() => _subject.ApplyPendingRestoreAsync(default));
        }

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                await _probe.SingleAsync().ConfigureAwait(false),
                Is.EqualTo(scenario == "missing snapshot" ? "unrelated" : "newer"));
            Assert.That(File.Exists(_pendingPath), Is.True);
            Assert.That(File.Exists(_appliedPath), Is.False);
            Assert.That(await File.ReadAllBytesAsync(rollbackPath).ConfigureAwait(false), Is.EqualTo(original));
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_RecognizesCompletedRequest_WhenStagedSnapshotIsGone()
    {
        // Arrange
        var original = await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false);
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.True);
        var applied = await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false);

        Directory.CreateDirectory(_stagingDirectory);
        await File.WriteAllBytesAsync(Path.Combine(_stagingDirectory, "rollback.db"), original).ConfigureAwait(false);
        pending["swapCommitted"] = true;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);

        // Act
        Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.False);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("newer"));
            Assert.That(await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false), Is.EqualTo(applied));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [TestCase(true, true)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(false, false, false)]
    public async Task ApplyPendingRestoreAsync_DistinguishesRecoveredOriginalFromCommittedSnapshot(
        bool restored,
        bool stagedFileAvailable,
        bool rollbackAvailable = true)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var stagedPath = Path.Combine(_stagingDirectory, "staged.db");
        if (rollbackAvailable)
        {
            File.Copy(_livePath, Path.Combine(_stagingDirectory, "rollback.db"));
        }

        if (restored)
        {
            File.Copy(stagedPath, _livePath, overwrite: true);
        }

        if (!stagedFileAvailable)
        {
            File.Delete(stagedPath);
        }

        var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        marker["swapCommitted"] = true;
        await File.WriteAllTextAsync(_pendingPath, marker.ToJsonString()).ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        var verified = restored;

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.EqualTo(verified));
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo(restored ? "backup" : "live"));
            Assert.That(File.Exists(_appliedPath), Is.EqualTo(verified));
            Assert.That(File.Exists(_failedPath), Is.EqualTo(!verified));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [TestCase(false, 0)]
    [TestCase(true, 0)]
    [TestCase(false, 3)]
    public async Task ApplyPendingRestoreAsync_PreservesOnlyLiveDatabase_WhenCommittedSnapshotIsInvalid(
        bool interruptFailure,
        int attempt)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        File.WriteAllBytes(Path.Combine(_stagingDirectory, "staged.db"), []);
        var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!.AsObject();
        marker.Remove("requestId");
        marker["swapCommitted"] = true;
        marker["attempt"] = attempt;
        await File.WriteAllTextAsync(_pendingPath, marker.ToJsonString()).ConfigureAwait(false);
        await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);

        if (interruptFailure)
        {
            Directory.CreateDirectory(_failedPath);
            Assert.That(
                () => _subject.ApplyPendingRestoreAsync(default),
                Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("newer"));
            Directory.Delete(_failedPath);
            await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'latest';").ConfigureAwait(false);
            File.WriteAllBytes(_livePath + "-journal", []);
        }

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);
        var retried = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(retried, Is.False);
            Assert.That(File.Exists(_livePath + "-journal"), Is.EqualTo(interruptFailure));
            Assert.That(
                await _probe.SingleAsync().ConfigureAwait(false),
                Is.EqualTo(interruptFailure ? "latest" : "newer"));
            Assert.That(File.Exists(_appliedPath), Is.False);
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [TestCase("empty")]
    [TestCase("truncated")]
    [TestCase("unrelated")]
    [TestCase("retired with malformed schema")]
    [TestCase("retired with missing migration")]
    [TestCase("retired with future migration")]
    [TestCase("empty", true)]
    [TestCase("unrelated", false, true)]
    public async Task ApplyPendingRestoreAsync_PreservesBothCopiesWhenRollbackIsUnusable(
        string damage,
        bool swapCommitted = false,
        bool validStage = false)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var staged = Path.Combine(_stagingDirectory, "staged.db");
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        if (!validStage)
        {
            File.WriteAllBytes(staged, []);
        }

        if (swapCommitted)
        {
            var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
            pending["swapCommitted"] = true;
            await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        }

        _file.DataSource = rollback;
        _snapshot.Database.SetConnectionString(_file.ConnectionString);
        switch (damage)
        {
            case "empty":
                File.WriteAllBytes(rollback, []);
                break;
            case "truncated":
                File.Copy(_livePath, rollback);
                using (var stream = File.OpenWrite(rollback))
                {
                    stream.SetLength(512);
                }

                break;
            case "unrelated":
                await _snapshot.Database.ExecuteSqlRawAsync(
                    "CREATE TABLE unrelated (id INTEGER);")
                    .ConfigureAwait(false);
                break;
            case "retired with malformed schema":
            case "retired with missing migration":
            case "retired with future migration":
                File.Copy(_livePath, rollback);
                await _snapshot.Database.ExecuteSqlRawAsync("""
                    INSERT INTO __EFMigrationsHistory VALUES ('20260820185956_audit_job_execution_id', '10');
                    """).ConfigureAwait(false);
                await _snapshot.Database.ExecuteSqlRawAsync(damage switch
                {
                    "retired with malformed schema" => "ALTER TABLE system_audit DROP COLUMN Data;",
                    "retired with missing migration" =>
                        "DELETE FROM __EFMigrationsHistory WHERE MigrationId LIKE '%_clustering';",
                    _ => "INSERT INTO __EFMigrationsHistory VALUES ('29990101000000_future', '10');"
                }).ConfigureAwait(false);
                break;
        }

        await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
        var liveBytes = await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false);
        var savedBytes = await File.ReadAllBytesAsync(rollback).ConfigureAwait(false);
        byte[] journal = [1, 2, 3];
        await File.WriteAllBytesAsync(_livePath + "-journal", journal).ConfigureAwait(false);

        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            Assert.ThrowsAsync<MagpieException>(() => _subject.ApplyPendingRestoreAsync(default));

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false), Is.EqualTo(liveBytes));
                Assert.That(await File.ReadAllBytesAsync(rollback).ConfigureAwait(false), Is.EqualTo(savedBytes));
                var sidecar = await File.ReadAllBytesAsync(_livePath + "-journal").ConfigureAwait(false);
                Assert.That(sidecar, Is.EqualTo(journal));
                Assert.That(File.Exists(_pendingPath), Is.True);
                Assert.That(File.Exists(staged), Is.True);
                Assert.That(File.Exists(_appliedPath), Is.False);
            }
        }

        Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("newer"));
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_RecoversOriginalWithSchemaAndWritesInWal()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        var source = Path.Combine(_directory.FullName, "wal-source.db");
        var sourceOptions = new SqliteConnectionStringBuilder { DataSource = source, Pooling = false };
        using (var connection = new SqliteConnection(sourceOptions.ConnectionString))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            SqliteUnicodeLower.Register(connection);
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;";
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            command.CommandText = _context.GetService<IMigrator>().GenerateScript() + Environment.NewLine +
                "INSERT INTO __EFMigrationsHistory VALUES ('20260820185956_audit_job_execution_id', '10');" +
                "CREATE TABLE probe (value TEXT); INSERT INTO probe VALUES ('rollback');";
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);

            foreach (var suffix in new[] { string.Empty, "-wal" })
            {
                using var input = File.Open(source + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var output = File.Create(rollback + suffix);
                await input.CopyToAsync(output).ConfigureAwait(false);
            }
        }

        Assert.That(new FileInfo(rollback + "-wal").Length, Is.Positive);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["swapCommitted"] = true;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        File.WriteAllBytes(_livePath, []);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("rollback"));
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ApplyPendingRestoreAsync_HandlesLiveJournalDuringSwapAndRollback(bool failAfterSwap)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var journalPath = _livePath + "-journal";
        byte[] journal = failAfterSwap ? [1, 2, 3] : [];
        await File.WriteAllBytesAsync(journalPath, journal).ConfigureAwait(false);
        if (failAfterSwap)
        {
            Directory.CreateDirectory(_appliedPath);
        }

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.EqualTo(!failAfterSwap));
            Assert.That(File.Exists(journalPath), Is.EqualTo(failAfterSwap));
            if (failAfterSwap)
            {
                Assert.That(await File.ReadAllBytesAsync(journalPath).ConfigureAwait(false), Is.EqualTo(journal));
            }

            Assert.That(
                await _probe.SingleAsync().ConfigureAwait(false),
                Is.EqualTo(failAfterSwap ? "live" : "backup"));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_ResumesRollback_WhenRecordingFailureWasInterrupted()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        File.Move(_livePath, Path.Combine(_stagingDirectory, "rollback.db"));
        File.WriteAllBytes(_livePath, []);
        var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        marker["swapCommitted"] = true;
        await File.WriteAllTextAsync(_pendingPath, marker.ToJsonString()).ConfigureAwait(false);
        Directory.CreateDirectory(_failedPath);

        Assert.That(
            () => _subject.ApplyPendingRestoreAsync(default),
            Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
        Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
        Directory.Delete(_failedPath);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(File.Exists(_appliedPath), Is.False);
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ApplyPendingRestoreAsync_PreservesWritesAfterCompletedRollback_WhenCleanupWasInterrupted(
        bool legacy)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!.AsObject();
        if (legacy)
        {
            pending.Remove("requestId");
        }

        pending["swapCommitted"] = true;
        pending["rollbackReason"] = "The restore failed.";
        var rollbackPath = Path.Combine(_stagingDirectory, "rollback.db");
        File.Move(_livePath, rollbackPath);
        File.WriteAllBytes(_livePath, []);
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);
        var failedRecord = await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false);

        Directory.CreateDirectory(_stagingDirectory);
        File.Copy(_livePath, rollbackPath);
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.False);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("newer"));
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Is.EqualTo(failedRecord));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_DistinguishesRequestsForTheSameBackupAtTheSameTime()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        File.WriteAllBytes(Path.Combine(_stagingDirectory, "staged.db"), []);
        Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.False);

        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.True);

        await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);

        // Act
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.True);
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
        }
    }

    [TestCase("-wal", true)]
    [TestCase("-shm", true)]
    [TestCase("-journal", true)]
    [TestCase("-wal", false)]
    [TestCase("-shm", false)]
    [TestCase("-journal", false)]
    [TestCase("-wal", true, true)]
    [TestCase("-shm", true, true)]
    [TestCase("-journal", true, true)]
    [TestCase("-wal", false, true)]
    [TestCase("-shm", false, true)]
    [TestCase("-journal", false, true)]
    public async Task Restore_AcceptsOnlyEmptySidecarsDuringStagingAndStartup(
        string suffix,
        bool empty,
        bool swapCommitted = false)
    {
        // Arrange
        byte[] contents = empty ? [] : [1, 2, 3];
        await File.WriteAllBytesAsync(_backupPath + suffix, contents).ConfigureAwait(false);
        if (!empty)
        {
            Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(_backupId, default));
            Assert.That(File.Exists(_pendingPath), Is.False);
            File.Delete(_backupPath + suffix);
        }

        Assert.That(await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false), Is.True);
        var staged = Path.Combine(_stagingDirectory, "staged.db");
        await File.WriteAllBytesAsync(staged + suffix, contents).ConfigureAwait(false);
        if (swapCommitted)
        {
            File.Move(_livePath, Path.Combine(_stagingDirectory, "rollback.db"));
            File.Copy(staged, _livePath);
            var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
            pending["swapCommitted"] = true;
            await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        }

        // Act
        var applied = await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(applied, Is.EqualTo(empty));
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo(empty ? "backup" : "live"));
            Assert.That(File.Exists(_appliedPath), Is.EqualTo(empty));
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [Test]
    public async Task ApplyPendingRestoreAsync_KeepsValidPendingRestore_WhenAnotherCandidateIsRejected()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(_directory.FullName, "backups", "20000101_000000.db"), string.Empty)
            .ConfigureAwait(false);

        // Act
        Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync("20000101_000000", default));

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));

            Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.True);

            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
            Assert.That(await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_failedPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
            Assert.That(await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false), Is.False);
        }
    }

    [Property("HostStarts", 2)]
    [Property("LegacyRestore", "from case")]
    [TestCase("empty", false, "rejected")]
    [TestCase("unrelated", false, "rejected")]
    [TestCase("empty", true, "rejected")]
    [TestCase("unrelated", true, "rejected")]
    [TestCase("unrelated", false, "initialized")]
    [TestCase("unrelated", true, "initialized")]
    [TestCase("unrelated", true, "different journal")]
    [TestCase("unrelated", false, "initialized", true)]
    [TestCase("unrelated", true, "initialized", true)]
    [TestCase("empty", false, "rejected", true)]
    [TestCase("empty", true, "rejected", true)]
    public async Task HostStartup_VerifiesOriginalBeforeClearingLegacyFailure(
        string candidate,
        bool missingStage,
        string scenario,
        bool pendingRemoved = false)
    {
        // Arrange
        File.Delete(_appliedPath);
        var staged = Path.Combine(_stagingDirectory, "staged.db");
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        if (missingStage)
        {
            File.Delete(staged);
        }

        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["swapCommitted"] = false;
        pending["attempt"] = missingStage ? 2 : 4;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        var reason = missingStage
            ? "The staged database file was missing."
            : "Exceeded the maximum of 3 restore attempts.";
        var failed = new JsonObject
        {
            ["backupId"] = _backupId,
            ["requestId"] = pending["requestId"]?.DeepClone(),
            ["reason"] = reason,
            ["failedAtUtc"] = pending["requestedAtUtc"]!.DeepClone()
        };
        await File.WriteAllTextAsync(_failedPath, failed.ToJsonString()).ConfigureAwait(false);
        if (pendingRemoved)
        {
            File.Delete(_pendingPath);
        }

        if (scenario == "initialized")
        {
            using var context = MagpieDbContextFactory.Create(_connectionString, [], []);
            await context.Database.MigrateAsync().ConfigureAwait(false);
            await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
        }
        else if (scenario == "different journal")
        {
            File.Copy(rollback, _livePath, overwrite: true);
            File.WriteAllBytes(rollback + "-journal", [1, 2, 3]);
        }

        var original = await File.ReadAllBytesAsync(rollback).ConfigureAwait(false);
        var liveBytes = await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false);
        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());
            if (pendingRemoved)
            {
                Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(_backupId, default));
            }

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await File.ReadAllBytesAsync(rollback).ConfigureAwait(false), Is.EqualTo(original));
                Assert.That(await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false), Is.EqualTo(liveBytes));
                Assert.That(File.Exists(staged), Is.EqualTo(!missingStage));
                Assert.That(File.Exists(_pendingPath), Is.EqualTo(!pendingRemoved));
                Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Does.Contain(reason));
                Assert.That(File.Exists(_appliedPath), Is.False);
            }
        }

        File.Delete(rollback + "-journal");
        File.Copy(rollback, _livePath, overwrite: true);
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Does.Contain(reason));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(File.Exists(rollback), Is.False);
            Assert.That(File.Exists(staged), Is.False);
        }

        if (pendingRemoved)
        {
            await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'after recovery';").ConfigureAwait(false);
            await _restart.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
            await _restart.AddMagpieExtensionsAsync().ConfigureAwait(false);
            var restarted = _restart.Build();
            await using (restarted.ConfigureAwait(false))
            {
                await restarted.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                    .ConfigureAwait(false);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("after recovery"));
                Assert.That(await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false), Is.True);
            }
        }
    }

    [Property("HostStarts", 1)]
    [TestCase("applied")]
    [TestCase("failed")]
    [TestCase("legacy rollback")]
    public async Task HostStartup_PreservesOriginalWhenCompletionRecordHasUnusableLiveDatabase(string record)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        var original = await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false);
        File.Move(_livePath, rollback);
        File.WriteAllBytes(_livePath, []);

        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!.AsObject();
        pending["swapCommitted"] = true;
        if (record == "applied")
        {
            var applied = new JsonObject
            {
                ["backupId"] = _backupId,
                ["requestId"] = pending["requestId"]!.DeepClone(),
                ["appliedAtUtc"] = pending["requestedAtUtc"]!.DeepClone()
            };
            await File.WriteAllTextAsync(_appliedPath, applied.ToJsonString()).ConfigureAwait(false);
        }
        else
        {
            if (record == "legacy rollback")
            {
                pending.Remove("requestId");
            }

            pending["rollbackReason"] = "Failed validation.";
            var failed = new JsonObject
            {
                ["backupId"] = _backupId,
                ["requestId"] = pending["requestId"]?.DeepClone(),
                ["reason"] = "Failed validation.",
                ["failedAtUtc"] = pending["requestedAtUtc"]!.DeepClone()
            };
            await File.WriteAllTextAsync(_failedPath, failed.ToJsonString()).ConfigureAwait(false);
        }

        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await File.ReadAllBytesAsync(rollback).ConfigureAwait(false), Is.EqualTo(original));
                Assert.That(new FileInfo(_livePath).Length, Is.Zero);
                Assert.That(File.Exists(_pendingPath), Is.True);
                Assert.That(File.Exists(_appliedPath), Is.False);
            }
        }
    }

    [Property("HostStarts", 1)]
    [Property("LegacyRestore", "from case")]
    [TestCase("empty")]
    [TestCase("unrelated")]
    [TestCase("empty", false)]
    [TestCase("unrelated", false)]
    public async Task HostStartup_PreservesRejectedLegacySwapAfterPendingCleanup(
        string candidate,
        bool rollbackAvailable = true)
    {
        // Arrange
        File.Delete(_pendingPath);
        var applied = await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false);
        var archived = Path.Combine(_stagingDirectory, "restore-applied.json");
        var staged = Path.Combine(_stagingDirectory, "staged.db");
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        var original = await File.ReadAllBytesAsync(rollback).ConfigureAwait(false);
        var rejected = await File.ReadAllBytesAsync(staged).ConfigureAwait(false);
        if (!rollbackAvailable)
        {
            File.Delete(rollback);
        }

        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false), Is.EqualTo(rejected));
                Assert.That(await File.ReadAllBytesAsync(staged).ConfigureAwait(false), Is.EqualTo(rejected));
                Assert.That(File.Exists(rollback), Is.EqualTo(rollbackAvailable));
                if (rollbackAvailable)
                {
                    Assert.That(await File.ReadAllBytesAsync(rollback).ConfigureAwait(false), Is.EqualTo(original));
                }

                Assert.That(File.Exists(_pendingPath), Is.False);
                Assert.That(File.Exists(_appliedPath), Is.False);
                Assert.That(await File.ReadAllTextAsync(archived).ConfigureAwait(false), Is.EqualTo(applied));
            }
        }
    }

    [Property("HostStarts", 1)]
    [Property("LegacyRestore", "from case")]
    [TestCase("unrelated")]
    [TestCase("valid")]
    [TestCase("unrelated", true)]
    public async Task HostStartup_ChecksSurvivingLegacySnapshotAfterPendingCleanup(
        string candidate,
        bool missingStage = false)
    {
        // Arrange
        File.Delete(_pendingPath);
        if (missingStage)
        {
            File.Delete(Path.Combine(_stagingDirectory, "staged.db"));
        }

        if (candidate == "unrelated")
        {
            using var restored = MagpieDbContextFactory.Create(_connectionString, [], []);
            await restored.Database.MigrateAsync().ConfigureAwait(false);
        }

        await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        var original = await File.ReadAllBytesAsync(rollback).ConfigureAwait(false);
        var valid = candidate == "valid";
        if (!valid)
        {
            Assert.ThrowsAsync<MagpieException>(() => _subject.StageRestoreAsync(_backupId, default));
        }

        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            if (valid)
            {
                await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
            }
            else
            {
                Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());
            }

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("newer"));
                Assert.That(await File.ReadAllBytesAsync(rollback).ConfigureAwait(false), Is.EqualTo(original));
                Assert.That(File.Exists(_appliedPath), Is.EqualTo(valid));
                Assert.That(File.Exists(_pendingPath), Is.False);
            }
        }
    }

    [Property("HostStarts", 2)]
    [Property("LegacyRestore", "valid")]
    [Test]
    public async Task HostStartup_IgnoresInterruptedCopyAfterCompletedLegacyRestore()
    {
        // Arrange
        await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);
        var applied = await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false);
        await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);

        const string nextId = "20000101_000000";
        File.Copy(_backupPath, Path.Combine(_directory.FullName, "backups", nextId + ".db"));
        await _subject.StageRestoreAsync(nextId, default).ConfigureAwait(false);
        var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;

        File.Delete(_pendingPath);
        File.WriteAllBytes(marker["stagedFilePath"]!.GetValue<string>(), [1, 2, 3]);

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("newer"));
            Assert.That(await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false), Is.EqualTo(applied));
            Assert.That(File.Exists(_pendingPath), Is.False);

            // Assert
        }

        await _subject.StageRestoreAsync(nextId, default).ConfigureAwait(false);
        await _restart.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _restart.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var restarted = _restart.Build();
        await using (restarted.ConfigureAwait(false))
        {
            await restarted.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
            Assert.That(await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false), Does.Contain(nextId));
        }
    }

    [Property("HostStarts", 1)]
    [TestCase(false)]
    [TestCase(true)]
    public async Task HostStartup_IgnoresOrphanedStagingWhenLiveIsHealthy(bool withRollback)
    {
        // Arrange
        Directory.CreateDirectory(_stagingDirectory);
        File.WriteAllBytes(Path.Combine(_stagingDirectory, "staged.db"), []);
        if (withRollback)
        {
            File.Copy(_livePath, Path.Combine(_stagingDirectory, "rollback.db"));
        }

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(File.Exists(_appliedPath), Is.False);
            Assert.That(File.Exists(_failedPath), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [Property("LegacyRestore", "valid")]
    [TestCase("applied", "{")]
    [TestCase("applied", "null")]
    [TestCase("failed", "{")]
    [TestCase("failed", "{}")]
    public async Task HostStartup_PreservesLaterWritesWhenCompletionRecordIsUnreadable(string result, string content)
    {
        // Arrange
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        var original = await File.ReadAllBytesAsync(rollback).ConfigureAwait(false);
        if (result == "failed")
        {
            File.Delete(_appliedPath);
            File.Copy(rollback, _livePath, overwrite: true);
            var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
            marker["rollbackReason"] = "Failed validation.";
            await File.WriteAllTextAsync(_pendingPath, marker.ToJsonString()).ConfigureAwait(false);
        }

        await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
        var pending = await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false);
        var fileName = $"restore-{result}.json";
        await File.WriteAllTextAsync(Path.Combine(_directory.FullName, fileName), content).ConfigureAwait(false);

        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("newer"));
                Assert.That(await File.ReadAllBytesAsync(rollback).ConfigureAwait(false), Is.EqualTo(original));
                Assert.That(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false), Is.EqualTo(pending));
                Assert.That(
                    await File.ReadAllTextAsync(Path.Combine(_directory.FullName, fileName)).ConfigureAwait(false),
                    Is.EqualTo(content));
            }
        }
    }

    [Property("HostStarts", 1)]
    [TestCase("restore-applied.json")]
    [TestCase("restore-failed.json")]
    [TestCase("restore-applied.json", true)]
    [TestCase("restore-failed.json", true)]
    [TestCase("restore-applied.json", true, true)]
    [TestCase("restore-failed.json", true, true)]
    public async Task HostStartup_CanApplyNewRequestWithStaleUnreadableResult(
        string fileName,
        bool interrupt = false,
        bool newResult = false)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var path = Path.Combine(_directory.FullName, fileName);
        await File.WriteAllTextAsync(path, "{").ConfigureAwait(false);
        if (interrupt)
        {
            // Stop the first attempt as it prepares the rollback copy, after persisting the retry count.
            var blocker = Path.Combine(_stagingDirectory, "rollback.db.tmp");
            Directory.CreateDirectory(blocker);
            Assert.That(
                () => _subject.ApplyPendingRestoreAsync(default),
                Throws.InstanceOf<IOException>().Or.InstanceOf<UnauthorizedAccessException>());
            Directory.Delete(blocker);

            var pending = await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(JsonNode.Parse(pending)!["attempt"]!.GetValue<int>(), Is.EqualTo(1));
                Assert.That(File.Exists(path), Is.False);
                Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            }

            if (newResult)
            {
                await File.WriteAllTextAsync(path, "{").ConfigureAwait(false);

                Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false), Is.EqualTo(pending));
                    Assert.That(await File.ReadAllTextAsync(path).ConfigureAwait(false), Is.EqualTo("{"));
                    Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
                }

                File.Delete(path);
            }
        }

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
            Assert.That(await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [TestCase("checkpointed WAL")]
    [TestCase("later writes")]
    [TestCase("legacy without snapshot")]
    public async Task HostStartup_RequiresProofOfCommittedSwapWhenStageIsMissing(string scenario)
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var staged = Path.Combine(_stagingDirectory, "staged.db");
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!.AsObject();
        marker["swapCommitted"] = true;
        marker["attempt"] = 3;
        if (scenario != "later writes")
        {
            marker.Remove("requestId");
            marker.Remove("snapshotHash");
        }

        if (scenario == "checkpointed WAL")
        {
            using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync().ConfigureAwait(false);
            SqliteUnicodeLower.Register(connection);
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA wal_autocheckpoint = 0;
                UPDATE probe SET value = 'checkpointed';
                """;
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);

            foreach (var suffix in new[] { string.Empty, "-wal" })
            {
                using var input = File.Open(_livePath + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var output = File.Create(rollback + suffix);
                await input.CopyToAsync(output).ConfigureAwait(false);
            }

            Assert.That(new FileInfo(rollback + "-wal").Length, Is.Positive);
        }
        else
        {
            File.Copy(_livePath, rollback);
            File.Copy(staged, _livePath, overwrite: true);
            if (scenario == "later writes")
            {
                await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
            }
        }

        File.Delete(staged);
        var pending = marker.ToJsonString();
        await File.WriteAllTextAsync(_pendingPath, pending).ConfigureAwait(false);
        var live = await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false);
        var original = await File.ReadAllBytesAsync(rollback).ConfigureAwait(false);
        Assert.That(live, Is.Not.EqualTo(original));

        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false), Is.EqualTo(live));
                Assert.That(await File.ReadAllBytesAsync(rollback).ConfigureAwait(false), Is.EqualTo(original));
                Assert.That(File.Exists(_appliedPath), Is.False);
                Assert.That(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false), Is.EqualTo(pending));
            }
        }
    }

    [Property("HostStarts", 1)]
    [Property("LegacyRestore", "valid")]
    [Test]
    public async Task HostStartup_ResumesLegacyCommittedSwapWithMatchingSnapshot()
    {
        // Arrange
        File.Delete(_appliedPath);

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
            Assert.That(await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [Test]
    public async Task HostStartup_RejectsStagedSnapshotReplacedWithAnotherValidDatabase()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        _file.DataSource = Path.Combine(_stagingDirectory, "staged.db");
        _snapshot.Database.SetConnectionString(_file.ConnectionString);
        await _snapshot.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'changed';").ConfigureAwait(false);

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_appliedPath), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [Property("LegacyRestore", "from case")]
    [TestCase("empty", "saved")]
    [TestCase("unrelated", "saved")]
    [TestCase("empty", "missing")]
    [TestCase("unrelated", "missing")]
    [TestCase("valid", "saved")]
    [TestCase("valid", "temporary")]
    [TestCase("valid", "saved", true)]
    public async Task HostStartup_PreservesUncertainSwapWhenPendingMarkerIsUnreadable(
        string candidate,
        string rollbackState,
        bool nullPath = false)
    {
        // Arrange
        File.Delete(_appliedPath);
        var staged = Path.Combine(_stagingDirectory, "staged.db");
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        var original = await File.ReadAllBytesAsync(rollback).ConfigureAwait(false);
        if (rollbackState == "missing")
        {
            File.Delete(rollback);
        }
        else if (rollbackState == "temporary")
        {
            File.Move(rollback, rollback + ".tmp");
            rollback += ".tmp";
        }

        if (candidate == "valid")
        {
            await _live.Database.ExecuteSqlRawAsync("UPDATE probe SET value = 'newer';").ConfigureAwait(false);
        }

        var liveBytes = await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false);
        var stagedBytes = await File.ReadAllBytesAsync(staged).ConfigureAwait(false);
        var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        marker["stagedFilePath"] = null;
        var unreadable = nullPath ? marker.ToJsonString() : "{";
        await File.WriteAllTextAsync(_pendingPath, unreadable).ConfigureAwait(false);

        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false), Is.EqualTo(unreadable));
                Assert.That(await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false), Is.EqualTo(liveBytes));
                Assert.That(await File.ReadAllBytesAsync(staged).ConfigureAwait(false), Is.EqualTo(stagedBytes));
                if (rollbackState != "missing")
                {
                    Assert.That(await File.ReadAllBytesAsync(rollback).ConfigureAwait(false), Is.EqualTo(original));
                }

                Assert.That(File.Exists(_appliedPath), Is.False);
            }
        }
    }

    [Property("HostStarts", 1)]
    [TestCase(false)]
    [TestCase(true)]
    public async Task HostStartup_AllowsFreshDatabaseWithoutRestoreEvidence(bool orphanedStage)
    {
        // Arrange
        File.Delete(_livePath);
        if (orphanedStage)
        {
            Directory.CreateDirectory(_stagingDirectory);
            File.WriteAllBytes(Path.Combine(_stagingDirectory, "staged.db"), []);
        }

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        using var database = MagpieDbContextFactory.Create(_connectionString, [], []);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await database.Database.GetPendingMigrationsAsync().ConfigureAwait(false), Is.Empty);
            Assert.That(File.Exists(_appliedPath), Is.False);
            Assert.That(File.Exists(_failedPath), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [TestCase(false)]
    [TestCase(true)]
    public async Task HostStartup_RetriesLaterRestoreAfterUnidentifiedMarkerFailure(bool swapped)
    {
        // Arrange
        await File.WriteAllTextAsync(_pendingPath, "{").ConfigureAwait(false);
        await _subject.ApplyPendingRestoreAsync(default).ConfigureAwait(false);
        var failed = await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false);
        var failure = JsonNode.Parse(failed)!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure["requestId"], Is.Null);
            Assert.That(failure["backupId"], Is.Null);
            Assert.That(failure["reason"]!.GetValue<string>(), Does.Contain("could not be parsed"));
        }

        var clock = new FakeTimeProvider(failure["failedAtUtc"]!.GetValue<DateTimeOffset>().AddMinutes(1));
        var subject = new SQLiteDatabaseManagementProvider(_context, _hostEnvironment, _settings, clock, _logger);
        await subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var marker = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        marker["attempt"] = 1;
        if (swapped)
        {
            File.Move(_livePath, Path.Combine(_stagingDirectory, "rollback.db"));
            File.Copy(marker["stagedFilePath"]!.GetValue<string>(), _livePath);
            marker["swapCommitted"] = true;
        }

        await File.WriteAllTextAsync(_pendingPath, marker.ToJsonString()).ConfigureAwait(false);

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Is.EqualTo(failed));
            Assert.That(await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_pendingPath), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [Test]
    public async Task HostStartup_ClearsUnreadableMarkerWithHealthyLiveDatabaseBeforeSwap()
    {
        // Arrange
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        await File.WriteAllTextAsync(_pendingPath, "{").ConfigureAwait(false);

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(
                await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false),
                Does.Contain("could not be parsed"));
            Assert.That(File.Exists(_appliedPath), Is.False);
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [Property("LegacyRestore", "from case")]
    [TestCase("empty", true)]
    [TestCase("unrelated", true)]
    [TestCase("empty", false)]
    [TestCase("unrelated", false)]
    public async Task HostStartup_StopsOnRejectedSwapWithoutOriginalUntilRepaired(
        string candidate,
        bool swapCommitted)
    {
        // Arrange
        var staged = Path.Combine(_stagingDirectory, "staged.db");
        var rollback = Path.Combine(_stagingDirectory, "rollback.db");
        var original = await File.ReadAllBytesAsync(rollback).ConfigureAwait(false);
        var rejected = await File.ReadAllBytesAsync(staged).ConfigureAwait(false);
        File.Delete(rollback);
        File.Delete(_appliedPath);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["attempt"] = 1;
        pending["swapCommitted"] = swapCommitted;
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);

        for (var startup = 0; startup < 2; startup++)
        {
            // Act
            var error = Assert.ThrowsAsync<MagpieException>(() => _builder.PrepareMagpieDatabaseAsync());

            // Assert
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error!.Message, Does.Contain("no rollback"));
                Assert.That(await File.ReadAllBytesAsync(_livePath).ConfigureAwait(false), Is.EqualTo(rejected));
                Assert.That(await File.ReadAllBytesAsync(staged).ConfigureAwait(false), Is.EqualTo(rejected));
                Assert.That(
                    await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false),
                    Does.Contain("rollbackReason"));
                Assert.That(File.Exists(_appliedPath), Is.False);
            }
        }

        await File.WriteAllBytesAsync(_livePath, original).ConfigureAwait(false);
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("live"));
            Assert.That(await File.ReadAllTextAsync(_failedPath).ConfigureAwait(false), Does.Contain(_backupId));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [TestCase("retry")]
    [TestCase("rollback")]
    [TestCase("live only")]
    public async Task HostStartup_AcceptsRetiredMigrationOnOriginalDuringRecovery(string scenario)
    {
        // Arrange
        const string retired = "20260820185956_audit_job_execution_id";
        await _live.Database.ExecuteSqlAsync(
            $"INSERT INTO __EFMigrationsHistory VALUES ({retired}, '10');")
            .ConfigureAwait(false);
        await _subject.StageRestoreAsync(_backupId, default).ConfigureAwait(false);
        var pending = JsonNode.Parse(await File.ReadAllTextAsync(_pendingPath).ConfigureAwait(false))!;
        pending["attempt"] = 1;
        pending["swapCommitted"] = scenario == "rollback";
        await File.WriteAllTextAsync(_pendingPath, pending.ToJsonString()).ConfigureAwait(false);
        if (scenario != "live only")
        {
            File.Copy(_livePath, Path.Combine(_stagingDirectory, "rollback.db"));
        }

        if (scenario == "rollback")
        {
            File.WriteAllBytes(_livePath, []);
        }

        var retry = scenario == "retry";
        if (!retry)
        {
            File.WriteAllBytes(Path.Combine(_stagingDirectory, "staged.db"), []);
        }

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        var applied = await _subject.GetAppliedMigrationsAsync(default).ConfigureAwait(false);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo(retry ? "backup" : "live"));
            Assert.That(applied.Contains(retired), Is.EqualTo(!retry));
            Assert.That(File.Exists(_appliedPath), Is.EqualTo(retry));
            Assert.That(File.Exists(_failedPath), Is.EqualTo(!retry));
            Assert.That(File.Exists(_pendingPath), Is.False);
            Assert.That(Directory.Exists(_stagingDirectory), Is.False);
        }
    }

    [Property("HostStarts", 1)]
    [TestCase(false)]
    [TestCase(true)]
    public async Task HostStartup_RestoresAndMigratesAnOlderCompatibleSnapshot(bool beforeAuditData)
    {
        // Arrange
        var path = Path.Combine(_directory.FullName, "backups", "20000101_000000.db");
        if (beforeAuditData)
        {
            File.Copy(_backupPath, path);
            _file.DataSource = path;
            _snapshot.Database.SetConnectionString(_file.ConnectionString);
            await _snapshot.Database.ExecuteSqlRawAsync(RemoveAuditData).ConfigureAwait(false);
            var options = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
            using var snapshot = MagpieDbContextFactory.Create(options.ConnectionString, [], []);
            var pending = await snapshot.Database.GetPendingMigrationsAsync().ConfigureAwait(false);
            Assert.That(pending.Single(), Does.EndWith("_audit_record_data"));
        }
        else
        {
            var target = _context.Database.GetMigrations().ElementAt(1);
            _file.DataSource = path;
            _snapshot.Database.SetConnectionString(_file.ConnectionString);
            await _snapshot.Database.ExecuteSqlRawAsync(
                _context.GetService<IMigrator>().GenerateScript(toMigration: target)
                    .Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal))
                .ConfigureAwait(false);
        }

        await _subject.StageRestoreAsync("20000101_000000", default).ConfigureAwait(false);

        // Act
        await _builder.PrepareMagpieDatabaseAsync().ConfigureAwait(false);
        await _builder.AddMagpieExtensionsAsync().ConfigureAwait(false);
        var app = _builder.Build();
        await using (app.ConfigureAwait(false))
        {
            await app.Services.GetRequiredService<DatabaseStartupService>().RunAsync(default)
                .ConfigureAwait(false);
        }

        using var restored = MagpieDbContextFactory.Create(_connectionString, [], []);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                await File.ReadAllTextAsync(_appliedPath).ConfigureAwait(false),
                Does.Contain("20000101_000000"));
            Assert.That(await restored.Database.GetPendingMigrationsAsync().ConfigureAwait(false), Is.Empty);
            if (beforeAuditData)
            {
                await _live.Database.ExecuteSqlRawAsync("SELECT Data FROM system_audit LIMIT 0;").ConfigureAwait(false);
                Assert.That(await _probe.SingleAsync().ConfigureAwait(false), Is.EqualTo("backup"));
            }
        }
    }
}
