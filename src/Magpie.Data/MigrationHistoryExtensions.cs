using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Magpie.Data;

internal static class MigrationHistoryExtensions
{
    public static string[] GetNewerMigrations(this DatabaseFacade database, IEnumerable<string> applied)
    {
        var newest = database.GetMigrations().Max(StringComparer.Ordinal);
        return [.. applied.Where(migration => string.CompareOrdinal(migration, newest) > 0)];
    }

    public static string? GetRestoreMigration(this DatabaseFacade database, IReadOnlyCollection<string> applied)
    {
        var generator = database.GetService<IMigrationsIdGenerator>();
        if (database.GetNewerMigrations(applied).Length > 0 || applied.Any(id => !generator.IsValidId(id)))
        {
            return null;
        }

        var known = database.GetMigrations().ToArray();
        return known.Length > 0 && applied.Contains(known[0], StringComparer.Ordinal)
            ? known.Last(id => applied.Contains(id, StringComparer.Ordinal))
            : null;
    }

    public static void ValidateRestoreMigrations(this DatabaseFacade database, IReadOnlyCollection<string> applied)
    {
        if (applied.Count > 0 && database.GetRestoreMigration(applied) is null)
        {
            throw new InvalidOperationException(
                $"The restored database contains unknown or incomplete migrations: {string.Join(", ", applied)}.");
        }
    }
}
