using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

using Magpie.Abstractions.Database;
using Magpie.Abstractions.Repositories;
using Magpie.Data;
using Magpie.Models;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

using Moq;

using Npgsql;

using NUnit.Framework;

using SqliteDbContextFactory = Magpie.Data.SQLite.MagpieDbContextFactory;

namespace Magpie.Test.Core.Host;

[TestFixture("sqlite")]
[TestFixture("postgresql")]
[NonParallelizable]
public sealed class MigrationRestoreTests(string provider)
{
    private DirectoryInfo _root = null!;
    private NpgsqlConnection? _admin;
    private string? _database;
    private ServiceProvider? _services;
    private IServiceScope? _scope;
    private MagpieDbContext _context = null!;
    private IHistoryRepository _history = null!;
    private IRecoverableDatabaseManagementProvider _recovery = null!;

    [SetUp]
    public async Task SetUp()
    {
        _root = Directory.CreateTempSubdirectory("magpie migration restore ");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new MagpieHostEnvironment(
            "node", false, false, "", "", "", _root.FullName, DateTime.UtcNow));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<DatabaseMigrationState>();

        string connectionString;
        if (provider == "postgresql")
        {
            var server = Environment.GetEnvironmentVariable("MAGPIE_TEST_POSTGRESQL");
            if (string.IsNullOrWhiteSpace(server))
            {
                Assert.Ignore("Set MAGPIE_TEST_POSTGRESQL to an isolated cluster with pg_dump and pg_restore on PATH.");
            }

            var options = new NpgsqlConnectionStringBuilder(server) { Database = "postgres", Pooling = false };
            _admin = new NpgsqlConnection(options.ConnectionString);
            await _admin.OpenAsync().ConfigureAwait(false);
            var database = $"migration_test_{Guid.NewGuid():N}";
            using var create = new NpgsqlCommand($"CREATE DATABASE {database}", _admin);
            await create.ExecuteNonQueryAsync().ConfigureAwait(false);
            _database = database;
            options.Database = database;
            connectionString = options.ConnectionString;
            services.AddMagpieDataPostgreSql(connectionString, [], []);
        }
        else
        {
            connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_root.FullName, "magpie.db"),
                Pooling = false
            }.ConnectionString;
            services.AddSingleton(Mock.Of<ISettingsRepository>());
            services.AddMagpieDataSqlite(connectionString, [], []);
        }

        _services = services.BuildServiceProvider();
        _scope = _services.CreateScope();
        _context = _scope.ServiceProvider.GetRequiredService<MagpieDbContext>();
        _history = _context.GetService<IHistoryRepository>();
        _recovery = (IRecoverableDatabaseManagementProvider)_scope.ServiceProvider
            .GetRequiredService<IDatabaseManagementProvider>();
    }

    [TearDown]
    public async Task TearDown()
    {
        if (_context is not null)
        {
            await _context.DisposeAsync().ConfigureAwait(false);
        }

        _scope?.Dispose();
        _scope = null;
        if (_services is not null)
        {
            await _services.DisposeAsync().ConfigureAwait(false);
            _services = null;
        }

        if (_admin is not null)
        {
            if (_database is not null)
            {
                using var drop = new NpgsqlCommand($"DROP DATABASE {_database}", _admin);
                await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
                _database = null;
            }

            await _admin.DisposeAsync().ConfigureAwait(false);
            _admin = null;
        }

        _root.Delete(recursive: true);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ApplyPendingRestoreAsync_RestoresOnlyWithoutNewerMigrations_WhenTheBackupHasARetiredOne(
        bool newer)
    {
        // Arrange
        const string retired = "20200101000000_retired";
        const string future = "29990101000000_future";
        var insertFuture = _history.GetInsertScript(new HistoryRow(future, "10.0.0"));
        await _context.Database.MigrateAsync().ConfigureAwait(false);
        await _context.Database.ExecuteSqlRawAsync(_history.GetInsertScript(new HistoryRow(retired, "10.0.0")))
            .ConfigureAwait(false);
        var unknown = await _recovery.GetUnknownMigrationsAsync().ConfigureAwait(false);
        if (newer && provider == "postgresql")
        {
            await _context.Database.ExecuteSqlRawAsync(insertFuture).ConfigureAwait(false);
        }

        var backup = await _recovery.BackupAsync(new()).ConfigureAwait(false);
        var staged = await _recovery.StageRestoreAsync(backup).ConfigureAwait(false);
        if (newer && provider == "sqlite")
        {
            var options = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_root.FullName, "restore-staging", "staged.db"),
                Pooling = false
            };
            using var stagedContext = SqliteDbContextFactory.Create(options.ConnectionString, [], []);
            await stagedContext.Database.ExecuteSqlRawAsync(insertFuture).ConfigureAwait(false);
        }

        await _context.Database.ExecuteSqlRawAsync(_history.GetDeleteScript(retired)).ConfigureAwait(false);
        await _context.Database.ExecuteSqlRawAsync(_history.GetDeleteScript(future)).ConfigureAwait(false);

        // Act
        var applied = await _recovery.ApplyPendingRestoreAsync().ConfigureAwait(false);
        var appliedAgain = await _recovery.ApplyPendingRestoreAsync().ConfigureAwait(false);

        // Assert
        var restored = await _recovery.GetAppliedMigrationsAsync().ConfigureAwait(false);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unknown, Is.Empty);
            Assert.That(staged, Is.True);
            Assert.That(applied, Is.EqualTo(!newer));
            Assert.That(appliedAgain, Is.False);
            Assert.That(restored.Contains(retired), Is.EqualTo(!newer));
            Assert.That(restored, Does.Not.Contain(future));
        }
    }
}
