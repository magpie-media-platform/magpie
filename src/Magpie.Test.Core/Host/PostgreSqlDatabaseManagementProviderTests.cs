using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

using Magpie.Data.PostgreSQL;
using Magpie.Models;

using Microsoft.Extensions.Logging.Abstractions;

using Npgsql;

using NUnit.Framework;

namespace Magpie.Test.Core.Host;

[TestFixture]
public sealed class PostgreSqlDatabaseManagementProviderTests
{
    [Test]
    public void CreateRestoreDatabaseNames_UsesDistinctNamesWithinThePostgreSqlIdentifierLimit()
    {
        var first = PostgreSqlDatabaseManagementProvider.CreateRestoreDatabaseNames();
        var next = PostgreSqlDatabaseManagementProvider.CreateRestoreDatabaseNames();
        var names = new[] { first.Restore, first.Previous, next.Restore, next.Previous };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(names, Is.Unique);
            Assert.That(names, Does.Not.Contain("magpie_restore"));
            Assert.That(names, Does.Not.Contain("magpie_previous"));
            foreach (var name in names)
            {
                Assert.That(Encoding.UTF8.GetByteCount(name), Is.InRange(1, 63));
            }
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task ApplyPendingRestoreAsync_PreservesOtherDatabasesAndCleansUpItsOwn(
        bool corruptArchive, bool maximumLengthName)
    {
        // Arrange
        var connectionString = Environment.GetEnvironmentVariable("MAGPIE_TEST_POSTGRESQL");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Assert.Ignore("Set MAGPIE_TEST_POSTGRESQL to an isolated cluster with pg_dump and pg_restore on PATH.");
        }

        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", Pooling = false };
        using var admin = new NpgsqlConnection(builder.ConnectionString);
        await admin.OpenAsync().ConfigureAwait(false);
        var prefix = $"restore_test_{Guid.NewGuid():N}";
        var database = maximumLengthName ? prefix.PadRight(63, 'x') : prefix;
        var created = new List<string>();
        var root = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { database, prefix + "_restore", prefix + "_previous" })
            {
                using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
                await create.ExecuteNonQueryAsync().ConfigureAwait(false);
                created.Add(name);
            }

            var others = await ReadOtherDatabasesAsync(admin, database).ConfigureAwait(false);
            builder.Database = database;
            await ExecuteAsync(builder.ConnectionString, """
                CREATE TABLE "__EFMigrationsHistory" ("MigrationId" text);
                CREATE TABLE probe (value text);
                INSERT INTO probe VALUES ('archive');
                """).ConfigureAwait(false);
            using var context = MagpieDbContextFactory.Create(builder.ConnectionString, [], []);
            var subject = new PostgreSqlDatabaseManagementProvider(
                context,
                new MagpieHostEnvironment("node", false, false, "", "", "", root.FullName, DateTime.UtcNow),
                TimeProvider.System,
                new PostgreSqlToolOptions(null),
                NullLogger<PostgreSqlDatabaseManagementProvider>.Instance);
            var backupId = await subject.BackupAsync(new()).ConfigureAwait(false);
            Assert.That(await subject.StageRestoreAsync(backupId).ConfigureAwait(false), Is.True);
            await ExecuteAsync(builder.ConnectionString, "UPDATE probe SET value = 'live'").ConfigureAwait(false);
            if (corruptArchive)
            {
                var archive = await subject.GetBackupFilePathAsync(backupId).ConfigureAwait(false);
                await File.WriteAllTextAsync(archive!, "invalid archive").ConfigureAwait(false);
            }

            // Act
            var applied = await subject.ApplyPendingRestoreAsync().ConfigureAwait(false);

            // Assert
            var remaining = await ReadOtherDatabasesAsync(admin, database).ConfigureAwait(false);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(applied, Is.EqualTo(!corruptArchive));
                Assert.That(remaining, Is.EquivalentTo(others));
                Assert.That(await ExecuteAsync(builder.ConnectionString, "SELECT value FROM probe")
                    .ConfigureAwait(false), Is.EqualTo(corruptArchive ? "live" : "archive"));
            }
        }
        finally
        {
            foreach (var name in created)
            {
                using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {name}", admin);
                await drop.ExecuteNonQueryAsync().ConfigureAwait(false);
            }

            root.Delete(recursive: true);
        }
    }

    private static async Task<List<(string Name, uint Id)>> ReadOtherDatabasesAsync(
        NpgsqlConnection admin, string database)
    {
        using var command = new NpgsqlCommand("SELECT datname, oid FROM pg_database WHERE datname <> @target", admin);
        command.Parameters.AddWithValue("target", database);
        using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        var databases = new List<(string, uint)>();
        while (await reader.ReadAsync().ConfigureAwait(false))
        {
            databases.Add((reader.GetString(0), await reader.GetFieldValueAsync<uint>(1).ConfigureAwait(false)));
        }

        return databases;
    }

    private static async Task<object?> ExecuteAsync(string connectionString, string sql)
    {
        using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync().ConfigureAwait(false);
    }
}
