using System.Linq;

using Magpie.Data;

using Microsoft.EntityFrameworkCore;

using NUnit.Framework;

using PostgreSqlDbContextFactory = Magpie.Data.PostgreSQL.MagpieDbContextFactory;
using SqliteDbContextFactory = Magpie.Data.SQLite.MagpieDbContextFactory;
using SqlServerDbContextFactory = Magpie.Data.SqlServer.MagpieDbContextFactory;

namespace Magpie.Test.Core;

[TestFixture]
public sealed class MigrationHistoryExtensionsTests
{
    [TestCase("sqlite")]
    [TestCase("postgresql")]
    [TestCase("sqlserver")]
    public void GetRestoreMigration_ReturnsTheLatestKnownMigration_WhenTheHistoryIsRestorable(string provider)
    {
        // Arrange
        const string retired = "20200101000000_retired";
        const string future = "29990101000000_future";
        using var context = provider switch
        {
            "postgresql" => PostgreSqlDbContextFactory.Create("Host=localhost;Database=unused", [], []),
            "sqlserver" => SqlServerDbContextFactory.Create("Server=localhost;Database=unused", [], []),
            _ => SqliteDbContextFactory.Create("Data Source=:memory:", [], [])
        };
        var database = context.Database;
        var known = database.GetMigrations().ToArray();
        var withGap = known.Where((_, index) => index != 1).ToArray();

        // Act
        var initial = database.GetRestoreMigration([known[0]]);
        var withRetired = database.GetRestoreMigration([.. known, retired]);
        var gapOutOfOrder = database.GetRestoreMigration([retired, .. withGap.Reverse()]);
        var withFuture = database.GetRestoreMigration([.. known, retired, future]);
        var malformed = database.GetRestoreMigration([.. known, "000_malformed"]);
        var withoutInitial = database.GetRestoreMigration([.. known.Skip(1)]);
        var onlyRetired = database.GetRestoreMigration([retired]);
        var empty = database.GetRestoreMigration([]);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(initial, Is.EqualTo(known[0]));
            Assert.That(withRetired, Is.EqualTo(known[^1]));
            Assert.That(gapOutOfOrder, Is.EqualTo(known[^1]));
            Assert.That(withFuture, Is.Null);
            Assert.That(malformed, Is.Null);
            Assert.That(withoutInitial, Is.Null);
            Assert.That(onlyRetired, Is.Null);
            Assert.That(empty, Is.Null);
        }
    }
}
