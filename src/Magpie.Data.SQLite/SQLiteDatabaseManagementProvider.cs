using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Abstractions;
using Magpie.Abstractions.Database;
using Magpie.Abstractions.Repositories;
using Magpie.Models;
using Magpie.Models.Arguments;
using Magpie.Models.Enums;

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;

using SQLitePCL;

namespace Magpie.Data.SQLite;

internal sealed class SQLiteDatabaseManagementProvider(
    MagpieDbContext context,
    MagpieHostEnvironment hostEnvironment,
    ISettingsRepository settingsRepository,
    TimeProvider timeProvider,
    ILogger<SQLiteDatabaseManagementProvider> logger) :
        IRecoverableDatabaseManagementProvider,
        IOptimizingDatabaseManagementProvider
{
    private const string SettingsGroupName = "SQLite.Database";
    private const string BackupDirectorySettingKey = "BackupDirectory";
    private const string DefaultBackupDirectory = "backups";
    private const string RestoreMarkerFileName = "restore-pending.json";
    private const string RestoreStagingDirectoryName = "restore-staging";
    private const string StagedDatabaseFileName = "staged.db";
    private const string RollbackDatabaseFileName = "rollback.db";
    private const string RollbackTempSuffix = ".tmp";
    private const string RestoreFailedFileName = "restore-failed.json";
    private const string UnreadableMarkerReason = "The restore marker file could not be parsed.";
    private const string RestoreAppliedFileName = "restore-applied.json";
    private const string OptimizedMarkerFileName = "db-optimized.json";
    private const int MaxRestoreAttempts = 3;

    private static readonly JsonSerializerOptions MarkerJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly string[] SidecarSuffixes = [WalSuffix, ShmSuffix, JournalSuffix];
    private static readonly SemaphoreSlim RestorePublication = new(1, 1);

    private static readonly Regex BackupIdFormat = new(
        @"^\d{8}_\d{6}(_\d{3})?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private const string NameSeparator = "__";
    private const string BackupMetadataExtension = ".metadata.json";
    private const string ManualBackupNamePrefix = "Manual ";
    private const string ScheduledBackupNamePrefix = "Scheduled ";
    private const int MaxNameLength = 80;

    private const string WalSuffix = "-wal";
    private const string ShmSuffix = "-shm";
    private const string JournalSuffix = "-journal";

    private bool? _canWriteBackupDirectory;

    private enum ValidationPurpose
    {
        Restore,
        Inventory,
        Recovery
    }

    public string Provider => "SQLite";

    public async Task<bool> CanConnectAsync(CancellationToken cancellationToken = default)
    {
        return await context.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyCollection<string>> GetAppliedMigrationsAsync(
        CancellationToken cancellationToken = default)
    {
        var applied = await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        return [.. applied];
    }

    public async Task<IReadOnlyCollection<string>> GetUnknownMigrationsAsync(
        CancellationToken cancellationToken = default)
    {
        var applied = await context.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        var newest = context.Database.GetMigrations().Max(StringComparer.Ordinal);
        return [.. applied.Where(migration => string.CompareOrdinal(migration, newest) > 0)];
    }

    private static string GetDataDirectory(string liveDatabasePath)
    {
        return Path.GetDirectoryName(liveDatabasePath)
            ?? throw new InvalidOperationException("The SQLite database path has no directory.");
    }

    private static string GetMarkerPath(string dataDirectory) =>
        Path.Combine(dataDirectory, RestoreMarkerFileName);

    private static string GetOptimizationMarkerPath(string dataDirectory) =>
        Path.Combine(dataDirectory, OptimizedMarkerFileName);

    private static async Task CopyDatabaseAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken cancellationToken)
    {
        var sourceConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Pooling = false
        };
        var destinationConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Pooling = false
        };

        using var sourceConnection = new SqliteConnection(sourceConnectionString.ConnectionString);
        using var destinationConnection = new SqliteConnection(destinationConnectionString.ConnectionString);

        await sourceConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await destinationConnection.OpenAsync(cancellationToken).ConfigureAwait(false);

        sourceConnection.BackupDatabase(destinationConnection);
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        var tempPath = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(
                tempPath,
                JsonSerializer.Serialize(value, MarkerJsonOptions),
                cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            File.Delete(tempPath);
            throw;
        }
    }

    private static void DeleteRollbackFiles(string rollbackPath)
    {
        File.Delete(rollbackPath);
        DeleteSidecars(rollbackPath);
        DeleteRollbackTempFiles(rollbackPath);
    }

    private static void DeleteRollbackTempFiles(string rollbackPath)
    {
        File.Delete(rollbackPath + RollbackTempSuffix);
        foreach (var suffix in SidecarSuffixes)
        {
            File.Delete(rollbackPath + suffix + RollbackTempSuffix);
        }
    }

    private static void SwapDatabaseIntoPlace(string stagedFilePath, string liveDatabasePath)
    {
        DeleteSidecars(liveDatabasePath);
        File.Copy(stagedFilePath, liveDatabasePath, overwrite: true);
    }

    private static IEnumerable<(string DatabaseSidecar, string OtherSidecar)> EnumerateSidecars(
        string databasePath,
        string otherPath)
    {
        foreach (var suffix in SidecarSuffixes)
        {
            yield return (databasePath + suffix, otherPath + suffix);
        }
    }

    private static async Task<string> GetSnapshotHashAsync(string path, CancellationToken cancellationToken)
    {
        using var file = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static async Task<bool> MatchesSnapshotAsync(
        string livePath,
        string snapshotPath,
        CancellationToken cancellationToken)
    {
        using var live = File.OpenRead(livePath);
        using var snapshot = File.OpenRead(snapshotPath);
        if (live.Length != snapshot.Length)
        {
            return false;
        }

        var liveHash = await SHA256.HashDataAsync(live, cancellationToken).ConfigureAwait(false);
        var snapshotHash = await SHA256.HashDataAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return liveHash.AsSpan().SequenceEqual(snapshotHash);
    }

    private static async Task<bool> MatchesRollbackAsync(
        string livePath,
        string rollbackPath,
        CancellationToken cancellationToken)
    {
        if (!await MatchesSnapshotAsync(livePath, rollbackPath, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        foreach (var (live, saved) in EnumerateSidecars(livePath, rollbackPath))
        {
            var liveLength = File.Exists(live) ? new FileInfo(live).Length : 0;
            var savedLength = File.Exists(saved) ? new FileInfo(saved).Length : 0;
            if (liveLength != savedLength ||
                (liveLength > 0 && !await MatchesSnapshotAsync(live, saved, cancellationToken).ConfigureAwait(false)))
            {
                return false;
            }
        }

        return true;
    }

    private static HashSet<(string Table, string Column, string Type, int Key, int Hidden)> ReadSchema(
        SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.name, c.name, c.type, c.pk, c.hidden
            FROM sqlite_master AS m, pragma_table_xinfo(m.name) AS c
            WHERE m.type = 'table';
            """;
        var columns = new HashSet<(string, string, string, int, int)>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            columns.Add((
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt32(3),
                reader.GetInt32(4)));
        }

        return columns;
    }

    private static bool HasSidecars(string databasePath, bool nonemptyOnly = false)
    {
        bool Present(string suffix)
        {
            var sidecar = new FileInfo(databasePath + suffix);
            return sidecar.Exists && (!nonemptyOnly || sidecar.Length > 0);
        }

        return SidecarSuffixes.Any(Present);
    }

    private static void DeleteSidecars(string databasePath)
    {
        foreach (var suffix in SidecarSuffixes)
        {
            File.Delete(databasePath + suffix);
        }
    }

    private static void CleanStaging(string dataDirectory)
    {
        var stagingDirectory = Path.Combine(dataDirectory, RestoreStagingDirectoryName);
        if (Directory.Exists(stagingDirectory))
        {
            Directory.Delete(stagingDirectory, recursive: true);
        }
    }

    private static BackupMetadata CreateFallbackBackupMetadata(string backupId, DateTime createdAtUtc)
    {
        return new BackupMetadata
        {
            BackupId = backupId,
            Kind = BackupKind.Manual,
            CreatedAtUtc = createdAtUtc
        };
    }

    private static string GetBackupMetadataPath(string backupPath)
    {
        return $"{backupPath}{BackupMetadataExtension}";
    }

    private static BackupKind ValidateBackupKind(BackupKind kind)
    {
        if (!Enum.IsDefined(typeof(BackupKind), kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Backup kind is not supported.");
        }

        return kind;
    }

    private static BackupKind NormalizeBackupKind(BackupKind kind)
    {
        return Enum.IsDefined(typeof(BackupKind), kind)
            ? kind
            : BackupKind.Manual;
    }

    private static string GetDefaultBackupName(BackupKind kind, string timestamp)
    {
        return kind switch
        {
            BackupKind.Scheduled => ScheduledBackupNamePrefix + timestamp,
            _ => ManualBackupNamePrefix + timestamp
        };
    }

    private static string SanitizeName(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == ' ')
            {
                builder.Append(ch);
            }
        }

        var sanitized = builder.ToString().Trim();

        if (sanitized.Length > MaxNameLength)
        {
            sanitized = sanitized[..MaxNameLength].TrimEnd();
        }

        return sanitized;
    }

    private static (string Id, string Name) ParseBackupFileName(string fileNameWithoutExtension)
    {
        var separatorIndex = fileNameWithoutExtension.IndexOf(NameSeparator, StringComparison.Ordinal);
        if (separatorIndex < 0)
        {
            return (fileNameWithoutExtension, fileNameWithoutExtension);
        }

        var id = fileNameWithoutExtension[..separatorIndex];
        var name = fileNameWithoutExtension[(separatorIndex + NameSeparator.Length)..].Trim();

        return (id, string.IsNullOrEmpty(name) ? id : name);
    }

    private static IEnumerable<string> FindBackupPaths(string backupDirectory, string backupId)
    {
        ValidateBackupId(backupId, nameof(backupId));

        if (!Directory.Exists(backupDirectory))
        {
            return [];
        }

        return Directory.EnumerateFiles(backupDirectory, $"{backupId}*.db")
            .Where(path => ParseBackupFileName(Path.GetFileNameWithoutExtension(path)).Id == backupId);
    }

    private static string? ResolveBackupPath(string backupDirectory, string backupId)
    {
        var matches = FindBackupPaths(backupDirectory, backupId).Take(2).ToArray();
        if (matches.Length > 1)
        {
            throw new MagpieException(
                $"Multiple SQLite backup files have ID {backupId}. Resolve the duplicate files before continuing.");
        }

        return matches.SingleOrDefault();
    }

    private static void ValidateBackupId(string backupId, string parameterName)
    {
        if (string.IsNullOrEmpty(backupId))
        {
            throw new ArgumentException("A backup ID is required.", parameterName);
        }

        if (!BackupIdFormat.IsMatch(backupId))
        {
            throw new ArgumentException(
                $"Backup ID {backupId} is not in the expected format.",
                parameterName);
        }
    }

    public async Task<string> BackupAsync(BackupCreateOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (await GetBackupDeniedReasonAsync(cancellationToken).ConfigureAwait(false) is { } deniedReason)
        {
            throw new MagpieException(deniedReason);
        }

        var backupDirectory = await GetBackupDirectoryAsync(cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var timestamp = now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var kind = ValidateBackupKind(options.Kind);
        var displayName = string.IsNullOrWhiteSpace(options.Name)
            ? GetDefaultBackupName(kind, timestamp)
            : options.Name.Trim();
        var sanitizedName = SanitizeName(displayName);

        var backupId = timestamp;
        if (FindBackupPaths(backupDirectory, backupId).Any())
        {
            backupId = $"{timestamp}_{now.Millisecond:D3}";
            if (FindBackupPaths(backupDirectory, backupId).Any())
            {
                throw new ArgumentException($"Backup {backupId} already exists.", nameof(options));
            }
        }

        var backupFileName = string.IsNullOrEmpty(sanitizedName)
            ? $"{backupId}.db"
            : $"{backupId}{NameSeparator}{sanitizedName}.db";
        var backupPath = Path.Combine(backupDirectory, backupFileName);
        var backupTempPath = backupPath + ".tmp";
        var metadataPath = GetBackupMetadataPath(backupPath);

        var metadata = new BackupMetadata
        {
            BackupId = backupId,
            Kind = kind,
            CreatedAtUtc = now
        };

        try
        {
            await CopyDatabaseAsync(GetLiveDatabasePath(), backupTempPath, cancellationToken).ConfigureAwait(false);
            await WriteJsonAsync(metadataPath, metadata, cancellationToken).ConfigureAwait(false);
            File.Move(backupTempPath, backupPath);
        }
        catch
        {
            File.Delete(backupTempPath);
            File.Delete(backupTempPath + JournalSuffix);
            File.Delete(metadataPath);
            throw;
        }

        return backupId;
    }

    public async Task<bool> StageRestoreAsync(string backupId, CancellationToken cancellationToken)
    {
        ValidateBackupId(backupId, nameof(backupId));

        var liveDatabasePath = GetLiveDatabasePath();
        var backupDirectory = await GetBackupDirectoryAsync(cancellationToken).ConfigureAwait(false);
        var backupPath = ResolveBackupPath(backupDirectory, backupId);

        if (backupPath is null)
        {
            return false;
        }

        if (await GetRestoreDeniedReasonAsync(cancellationToken).ConfigureAwait(false) is { } deniedReason)
        {
            throw new MagpieException(deniedReason);
        }

        if (HasSidecars(backupPath, nonemptyOnly: true))
        {
            throw new MagpieException("The SQLite backup has unexpected sidecar files.");
        }

        var dataDirectory = GetDataDirectory(liveDatabasePath);
        var stagingDirectory = Path.Combine(dataDirectory, RestoreStagingDirectoryName);
        var markerPath = GetMarkerPath(dataDirectory);

        if ((Directory.CreateDirectory(stagingDirectory).Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new MagpieException("The restore staging directory must not be a link.");
        }

        using var source = File.OpenRead(backupPath);
        var defaultStagedPath = Path.Combine(stagingDirectory, StagedDatabaseFileName);

        var stagedFilePath = File.Exists(markerPath) || HasSidecars(defaultStagedPath) ||
            File.Exists(Path.Combine(dataDirectory, RestoreAppliedFileName)) ||
            File.Exists(Path.Combine(dataDirectory, RestoreFailedFileName)) ||
            File.Exists(Path.Combine(stagingDirectory, RollbackDatabaseFileName))
            ? Path.Combine(stagingDirectory, Path.GetRandomFileName())
            : defaultStagedPath;
        FileStream destination;
        try
        {
            destination = File.Open(stagedFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException) when (File.Exists(stagedFilePath))
        {
            stagedFilePath = Path.Combine(stagingDirectory, Path.GetRandomFileName());
            destination = File.Open(stagedFilePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }

        RestorePendingMarker? previous;
        try
        {
            await using (destination.ConfigureAwait(false))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            }

            if (GetRestoreValidationError(stagedFilePath) is { } error)
            {
                throw new MagpieException(error);
            }

            var marker = new RestorePendingMarker
            {
                RequestId = Guid.NewGuid(),
                StagedFilePath = stagedFilePath,
                SnapshotHash = await GetSnapshotHashAsync(stagedFilePath, cancellationToken).ConfigureAwait(false),
                BackupId = backupId,
                RequestedAtUtc = timeProvider.GetUtcNow().UtcDateTime
            };

            previous = await PublishRestoreAsync(
                markerPath,
                stagingDirectory,
                marker,
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            File.Delete(stagedFilePath);
            throw;
        }

        if (previous?.StagedFilePath is { } superseded && superseded != stagedFilePath &&
            Path.GetDirectoryName(superseded) == stagingDirectory)
        {
            try
            {
                if ((File.GetAttributes(stagingDirectory) & FileAttributes.ReparsePoint) == 0)
                {
                    File.Delete(superseded);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not remove superseded SQLite snapshot {SnapshotPath}.", superseded);
            }
        }

        logger.LogInformation("Staged backup {BackupId} for restore at next host startup.", backupId);

        return true;
    }

    public async Task<bool> ApplyPendingRestoreAsync(CancellationToken cancellationToken)
    {
        var liveDatabasePath = GetLiveDatabasePath();
        var dataDirectory = GetDataDirectory(liveDatabasePath);
        var markerPath = GetMarkerPath(dataDirectory);

        var stagingDirectory = Path.Combine(dataDirectory, RestoreStagingDirectoryName);
        var rollbackPath = Path.Combine(stagingDirectory, RollbackDatabaseFileName);
        if (!File.Exists(markerPath))
        {
            await CheckInterruptedCleanupAsync(liveDatabasePath, rollbackPath, newCandidate: null, cancellationToken)
                .ConfigureAwait(false);
            return false;
        }

        var marker = await ReadMarkerAsync<RestorePendingMarker>(markerPath, cancellationToken).ConfigureAwait(false);
        if (marker is null || string.IsNullOrWhiteSpace(marker.StagedFilePath) ||
            string.IsNullOrWhiteSpace(marker.BackupId) || !BackupIdFormat.IsMatch(marker.BackupId) ||
            marker.RequestedAtUtc == default)
        {
            var rollbackEvidence = Directory.Exists(stagingDirectory) &&
                Directory.EnumerateFileSystemEntries(stagingDirectory, RollbackDatabaseFileName + "*").Any();
            if (rollbackEvidence || GetRecoveryValidationError(liveDatabasePath) is not null)
            {
                throw new MagpieException(
                    "The SQLite restore marker is unreadable and a database swap may have started. " +
                    "Startup stopped to preserve the database and restore files for manual recovery.");
            }

            logger.LogError(
                "Restore marker {MarkerPath} is unusable. The live database passed recovery validation.",
                markerPath);
            await RecordRestoreFailedAsync(
                dataDirectory,
                pending: null,
                reason: UnreadableMarkerReason,
                cancellationToken).ConfigureAwait(false);
            ClearMarkerAndStaging(dataDirectory);
            return false;
        }

        if (await CheckRestoreCompletionAsync(dataDirectory, liveDatabasePath, rollbackPath, marker, cancellationToken)
            .ConfigureAwait(false))
        {
            logger.LogInformation(
                "Restore of backup {BackupId} already finished. Clearing its marker and staging.",
                marker.BackupId);
            ClearMarkerAndStaging(dataDirectory);
            return false;
        }

        if (marker.SwapCommitted && marker.RollbackReason is null && File.Exists(liveDatabasePath))
        {
            var stagedExists = File.Exists(marker.StagedFilePath);
            var matches = marker.SnapshotHash is { } expected
                ? expected == await GetSnapshotHashAsync(liveDatabasePath, cancellationToken).ConfigureAwait(false)
                : stagedExists && await MatchesSnapshotAsync(liveDatabasePath, marker.StagedFilePath, cancellationToken)
                    .ConfigureAwait(false);
            var liveSidecars = HasSidecars(liveDatabasePath, nonemptyOnly: true);
            var uncertain = liveSidecars ||
                (!matches && (!stagedExists || GetRecoveryValidationError(liveDatabasePath) is null));
            if (uncertain && File.Exists(rollbackPath) &&
                !await MatchesRollbackAsync(liveDatabasePath, rollbackPath, cancellationToken).ConfigureAwait(false))
            {
                throw new MagpieException(
                    "The live SQLite database cannot be identified as the requested snapshot or the original. " +
                    "Startup stopped to preserve both copies for manual recovery.");
            }

            if (!matches || liveSidecars || HasSidecars(marker.StagedFilePath, nonemptyOnly: true))
            {
                await FailRestoreAsync(
                    marker,
                    "The database does not match the pending restore.",
                    cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        var attempted = marker with { Attempt = marker.Attempt + 1, UnverifiedLegacyRestore = false };
        await WriteJsonAsync(markerPath, attempted, cancellationToken).ConfigureAwait(false);

        if (attempted.RollbackReason is { } reason)
        {
            await FailRestoreAsync(attempted, reason, cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (attempted.Attempt > MaxRestoreAttempts)
        {
            await FailRestoreAsync(
                attempted,
                $"Exceeded the maximum of {MaxRestoreAttempts} restore attempts.",
                cancellationToken).ConfigureAwait(false);
            return false;
        }

        if (!attempted.SwapCommitted)
        {
            var error = GetRestoreValidationError(attempted.StagedFilePath);
            if (error is null && attempted.SnapshotHash is { } hash &&
                hash != await GetSnapshotHashAsync(attempted.StagedFilePath, cancellationToken).ConfigureAwait(false))
            {
                error = "The staged database has changed since the restore was requested.";
            }

            if (error is not null)
            {
                await FailRestoreAsync(attempted, error, cancellationToken).ConfigureAwait(false);
                return false;
            }

            logger.LogInformation(
                "Applying restore of backup {BackupId} (attempt {Attempt}).",
                attempted.BackupId,
                attempted.Attempt);

            SaveLiveDatabaseForRollback(liveDatabasePath, rollbackPath);
            SwapDatabaseIntoPlace(attempted.StagedFilePath, liveDatabasePath);

            attempted = attempted with { SwapCommitted = true };
            await WriteJsonAsync(markerPath, attempted, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            logger.LogInformation(
                "Continuing restore of backup {BackupId} (attempt {Attempt}); database swap already complete.",
                attempted.BackupId,
                attempted.Attempt);
        }

        try
        {
            if (GetRestoreValidationError(liveDatabasePath) is { } validationError)
            {
                throw new InvalidOperationException(validationError);
            }

            await RecordRestoreAppliedAsync(
                dataDirectory,
                attempted,
                cancellationToken).ConfigureAwait(false);

            ClearMarkerAndStaging(dataDirectory);
            logger.LogInformation("Applied restore of backup {BackupId}.", attempted.BackupId);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Could not complete the restore of backup {BackupId}.",
                attempted.BackupId);

            await FailRestoreAsync(attempted, ex.Message, cancellationToken).ConfigureAwait(false);
            return false;
        }
    }

    public async Task<IEnumerable<BackupInfo>> ListBackupsAsync(CancellationToken cancellationToken)
    {
        var backupDirectory = await GetBackupDirectoryAsync(cancellationToken).ConfigureAwait(false);

        if (!Directory.Exists(backupDirectory))
        {
            return [];
        }

        return Directory.GetFiles(backupDirectory, "*.db")
            .Select(CreateBackupInfo)
            .OfType<BackupInfo>()
            .OrderByDescending(backup => backup.CreatedAt)
            .ToList();
    }

    public async Task<bool> DeleteBackupAsync(string backupId, CancellationToken cancellationToken)
    {
        ValidateBackupId(backupId, nameof(backupId));

        var backupDirectory = await GetBackupDirectoryAsync(cancellationToken).ConfigureAwait(false);
        var backupPath = ResolveBackupPath(backupDirectory, backupId);

        if (backupPath is null)
        {
            return false;
        }

        if (await GetDeleteDeniedReasonAsync(cancellationToken).ConfigureAwait(false) is { } deniedReason)
        {
            throw new MagpieException(deniedReason);
        }

        File.Delete(backupPath);
        File.Delete(GetBackupMetadataPath(backupPath));

        return true;
    }

    public async Task<string?> GetBackupFilePathAsync(string backupId, CancellationToken cancellationToken)
    {
        ValidateBackupId(backupId, nameof(backupId));

        var backupDirectory = await GetBackupDirectoryAsync(cancellationToken).ConfigureAwait(false);

        return ResolveBackupPath(backupDirectory, backupId);
    }

    public Task<string?> GetBackupDeniedReasonAsync(CancellationToken cancellationToken)
    {
        return GetBackupDirectoryDeniedReasonAsync("Create", cancellationToken);
    }

    public async Task<string?> GetRestoreDeniedReasonAsync(CancellationToken cancellationToken)
    {
        using var connection = new SqliteConnection(CreatePoolingDisabledConnectionString());
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

        return raw.sqlite3_db_readonly(connection.Handle, "main") == 0
            ? null
            : "Restore needs write access to the database file";
    }

    public Task<string?> GetDeleteDeniedReasonAsync(CancellationToken cancellationToken)
    {
        return GetBackupDirectoryDeniedReasonAsync("Delete", cancellationToken);
    }

    public async Task<DateTime?> GetLastOptimizedAsync(CancellationToken cancellationToken)
    {
        var dataDirectory = GetDataDirectory(GetLiveDatabasePath());
        var markerPath = GetOptimizationMarkerPath(dataDirectory);
        if (!File.Exists(markerPath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(markerPath, cancellationToken).ConfigureAwait(false);
            var marker = JsonSerializer.Deserialize<OptimizationMarker>(json, MarkerJsonOptions);
            return marker is null || marker.OptimizedAtUtc == default ? null : marker.OptimizedAtUtc;
        }
        catch (JsonException ex)
        {
            logger.LogWarning(
                ex,
                "Reading optimization marker {MarkerPath} failed; reporting no optimization date.",
                markerPath);
            return null;
        }
    }

    public async Task OptimizeAsync(CancellationToken cancellationToken)
    {
        var liveDatabasePath = GetLiveDatabasePath();
        var connectionString = CreatePoolingDisabledConnectionString();

        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        SqliteUnicodeLower.Register(connection);
        using var command = connection.CreateCommand();
        command.CommandText = "VACUUM; PRAGMA wal_checkpoint(TRUNCATE);";

        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        var marker = new OptimizationMarker
        {
            OptimizedAtUtc = timeProvider.GetUtcNow().UtcDateTime
        };
        await WriteJsonAsync(
            GetOptimizationMarkerPath(GetDataDirectory(liveDatabasePath)),
            marker,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<RestorePendingMarker?> PublishRestoreAsync(
        string markerPath,
        string stagingDirectory,
        RestorePendingMarker marker,
        CancellationToken cancellationToken)
    {
        await RestorePublication.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rollbackPath = Path.Combine(stagingDirectory, RollbackDatabaseFileName);
            RestorePendingMarker? previous = null;
            if (File.Exists(markerPath))
            {
                if (File.Exists(rollbackPath))
                {
                    throw new MagpieException("An earlier database restore is still in progress.");
                }

                previous = await ReadMarkerAsync<RestorePendingMarker>(markerPath, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                await CheckInterruptedCleanupAsync(
                    GetLiveDatabasePath(),
                    rollbackPath,
                    marker.StagedFilePath,
                    cancellationToken).ConfigureAwait(false);
                DeleteRollbackFiles(rollbackPath);
            }

            await WriteJsonAsync(markerPath, marker, cancellationToken).ConfigureAwait(false);
            return previous;
        }
        finally
        {
            RestorePublication.Release();
        }
    }

    private async Task CheckInterruptedCleanupAsync(
        string liveDatabasePath,
        string rollbackPath,
        string? newCandidate,
        CancellationToken cancellationToken)
    {
        var stagingDirectory = GetDataDirectory(rollbackPath);
        if (!Directory.Exists(stagingDirectory))
        {
            return;
        }

        var stagedPath = Path.Combine(stagingDirectory, StagedDatabaseFileName);
        var hasRollback = File.Exists(rollbackPath);
        var hasStaged = stagedPath != newCandidate && File.Exists(stagedPath);
        var archivedPath = Path.Combine(stagingDirectory, RestoreAppliedFileName);
        if (!File.Exists(archivedPath))
        {
            var dataDirectory = GetDataDirectory(liveDatabasePath);
            var appliedPath = Path.Combine(dataDirectory, RestoreAppliedFileName);
            var failedPath = Path.Combine(dataDirectory, RestoreFailedFileName);
            var hasApplied = File.Exists(appliedPath);
            var hasFailed = File.Exists(failedPath);
            if (!hasRollback && (!hasStaged || (!hasApplied && !hasFailed)))
            {
                return;
            }

            var applied = hasApplied
                ? await ReadMarkerAsync<RestoreAppliedMarker>(appliedPath, cancellationToken).ConfigureAwait(false)
                : null;
            var failed = hasFailed
                ? await ReadMarkerAsync<RestoreFailedMarker>(failedPath, cancellationToken).ConfigureAwait(false)
                : null;
            var lastApplied = hasApplied && (failed is null || applied is null ||
                applied.AppliedAtUtc >= failed.FailedAtUtc);
            var lastFailed = hasFailed && (applied is null || failed is null ||
                failed.FailedAtUtc >= applied.AppliedAtUtc);

            var usable = GetRecoveryValidationError(liveDatabasePath) is null;
            var unverifiedSuccess = lastApplied && applied?.RequestId is null &&
                (!hasStaged || GetRestoreValidationError(stagedPath) is not null);
            var verifyOriginal = lastFailed && failed?.RequestId is null && hasRollback;
            if (usable && !unverifiedSuccess && (!verifyOriginal ||
                await MatchesRollbackAsync(liveDatabasePath, rollbackPath, cancellationToken).ConfigureAwait(false)))
            {
                if (verifyOriginal && newCandidate is null)
                {
                    if (hasStaged)
                    {
                        File.Delete(stagedPath);
                        DeleteSidecars(stagedPath);
                    }

                    DeleteRollbackFiles(rollbackPath);
                }

                return;
            }

            if (lastApplied)
            {
                File.Move(appliedPath, archivedPath);
            }
        }

        throw new MagpieException(
            "Cannot verify the database after interrupted SQLite restore cleanup. " +
            "Startup stopped to preserve the database and restore files for manual recovery.");
    }

    private void RollBackDatabase(string rollbackPath, string liveDatabasePath)
    {
        if (!File.Exists(rollbackPath))
        {
            if (GetRecoveryValidationError(liveDatabasePath) is { } error)
            {
                throw new MagpieException(
                    $"The SQLite restore failed and no rollback copy is available. {error} " +
                    "Startup stopped to preserve the database and restore files for manual recovery.");
            }

            return;
        }

        EnsureUsableRollback(rollbackPath);
        DeleteSidecars(liveDatabasePath);
        File.Copy(rollbackPath, liveDatabasePath, overwrite: true);
        foreach (var (live, saved) in EnumerateSidecars(liveDatabasePath, rollbackPath))
        {
            if (File.Exists(saved))
            {
                File.Copy(saved, live, overwrite: true);
            }
        }
    }

    private void EnsureUsableRollback(string rollbackPath)
    {
        if (GetRecoveryValidationError(rollbackPath) is { } error)
        {
            throw new MagpieException(
                $"The SQLite rollback copy is unusable. {error} " +
                "Startup stopped to preserve the database and restore files for manual recovery.");
        }
    }

    private string? GetRecoveryValidationError(string databasePath)
    {
        if (!File.Exists(databasePath) || !HasSidecars(databasePath, nonemptyOnly: true))
        {
            return GetDatabaseValidationError(databasePath, ValidationPurpose.Recovery);
        }

        var copy = Path.Combine(Path.GetDirectoryName(databasePath)!, Path.GetRandomFileName());
        File.Copy(databasePath, copy);
        try
        {
            foreach (var (source, destination) in EnumerateSidecars(databasePath, copy))
            {
                if (File.Exists(source) && !source.EndsWith(ShmSuffix, StringComparison.Ordinal))
                {
                    File.Copy(source, destination);
                }
            }

            return GetDatabaseValidationError(copy, ValidationPurpose.Recovery, recoverSidecars: true);
        }
        finally
        {
            DeleteSidecars(copy);
            File.Delete(copy);
        }
    }

    private async Task FailRestoreAsync(
        RestorePendingMarker marker,
        string reason,
        CancellationToken cancellationToken)
    {
        var liveDatabasePath = GetLiveDatabasePath();
        var dataDirectory = GetDataDirectory(liveDatabasePath);
        var rollbackPath = Path.Combine(dataDirectory, RestoreStagingDirectoryName, RollbackDatabaseFileName);

        logger.LogError("Restore of backup {BackupId} failed: {Reason}", marker.BackupId, reason);

        var interrupted = marker.RollbackReason is not null || (marker.Attempt > 1 && File.Exists(liveDatabasePath));
        if (marker.SwapCommitted || interrupted || File.Exists(rollbackPath))
        {
            if (marker.RollbackReason is null)
            {
                await WriteJsonAsync(
                    GetMarkerPath(dataDirectory),
                    marker with { RollbackReason = reason },
                    cancellationToken).ConfigureAwait(false);
            }

            RollBackDatabase(rollbackPath, liveDatabasePath);
        }

        await RecordRestoreFailedAsync(dataDirectory, marker, reason, cancellationToken).ConfigureAwait(false);
        ClearMarkerAndStaging(dataDirectory);
    }

    private async Task RecordRestoreFailedAsync(
        string dataDirectory,
        RestorePendingMarker? pending,
        string reason,
        CancellationToken cancellationToken)
    {
        var marker = new RestoreFailedMarker
        {
            RequestId = pending?.RequestId,
            BackupId = pending?.BackupId,
            Reason = reason,
            FailedAtUtc = timeProvider.GetUtcNow().UtcDateTime
        };
        await WriteJsonAsync(
            Path.Combine(dataDirectory, RestoreFailedFileName),
            marker,
            cancellationToken).ConfigureAwait(false);
    }

    private void ClearMarkerAndStaging(string dataDirectory)
    {
        try
        {
            File.Delete(GetMarkerPath(dataDirectory));
            CleanStaging(dataDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Clearing the restore marker and staging in {DataDirectory} failed.", dataDirectory);
        }
    }

    private string GetLiveDatabasePath()
    {
        var connectionString = context.Database.GetDbConnection().ConnectionString
            ?? throw new InvalidOperationException("No SQLite connection string is configured.");
        var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            throw new InvalidOperationException("The SQLite connection string has no data source.");
        }

        return Path.GetFullPath(dataSource);
    }

    private string CreatePoolingDisabledConnectionString()
    {
        var connectionString = context.Database.GetDbConnection().ConnectionString
            ?? throw new InvalidOperationException("No SQLite connection string is configured.");
        var builder = new SqliteConnectionStringBuilder(connectionString)
        {
            Pooling = false
        };

        return builder.ConnectionString;
    }

    private async Task<bool> CheckRestoreCompletionAsync(
        string dataDirectory,
        string liveDatabasePath,
        string rollbackPath,
        RestorePendingMarker marker,
        CancellationToken cancellationToken)
    {
        // Older records only identify a restore by its backup and time.
        bool Matches(Guid? requestId, string? backupId, DateTime finishedAtUtc) =>
            backupId == marker.BackupId &&
            requestId == marker.RequestId &&
            (requestId.HasValue || finishedAtUtc >= marker.RequestedAtUtc);

        var appliedPath = Path.Combine(dataDirectory, RestoreAppliedFileName);
        var failedPath = Path.Combine(dataDirectory, RestoreFailedFileName);
        var hasApplied = File.Exists(appliedPath);
        var hasFailed = File.Exists(failedPath);
        var applied = hasApplied
            ? await ReadMarkerAsync<RestoreAppliedMarker>(appliedPath, cancellationToken).ConfigureAwait(false)
            : null;
        var failed = hasFailed
            ? await ReadMarkerAsync<RestoreFailedMarker>(failedPath, cancellationToken).ConfigureAwait(false)
            : null;

        var interrupted = marker.SwapCommitted || marker.Attempt > 0 || marker.RollbackReason is not null ||
            marker.UnverifiedLegacyRestore || File.Exists(rollbackPath);
        var invalidApplied = hasApplied && (applied is null || applied.AppliedAtUtc == default ||
            string.IsNullOrWhiteSpace(applied.BackupId) || !BackupIdFormat.IsMatch(applied.BackupId));

        var priorParseFailure = failed is { RequestId: null, BackupId: null, Reason: UnreadableMarkerReason } &&
            failed.FailedAtUtc != default && failed.FailedAtUtc <= marker.RequestedAtUtc;
        var invalidFailed = hasFailed && !priorParseFailure && (failed is null || failed.FailedAtUtc == default ||
            string.IsNullOrWhiteSpace(failed.Reason) || string.IsNullOrWhiteSpace(failed.BackupId) ||
            !BackupIdFormat.IsMatch(failed.BackupId));
        if (interrupted && (invalidApplied || invalidFailed))
        {
            throw new MagpieException(
                "The SQLite restore result is unreadable. Startup stopped to preserve the live database " +
                "and restore files for manual recovery.");
        }

        if (invalidApplied)
        {
            File.Move(appliedPath, $"{appliedPath}.{Guid.NewGuid():N}.unreadable");
            applied = null;
        }

        if (invalidFailed)
        {
            File.Move(failedPath, $"{failedPath}.{Guid.NewGuid():N}.unreadable");
            failed = null;
        }

        var recorded = applied is not null && Matches(applied.RequestId, applied.BackupId, applied.AppliedAtUtc);
        if (recorded || marker.UnverifiedLegacyRestore)
        {
            var stagedExists = File.Exists(marker.StagedFilePath);
            var verified = marker.RequestId.HasValue ||
                (stagedExists && GetRestoreValidationError(marker.StagedFilePath) is null);
            if (verified && GetRecoveryValidationError(liveDatabasePath) is null)
            {
                return true;
            }

            var canRollBack = stagedExists && File.Exists(rollbackPath) && File.Exists(liveDatabasePath) &&
                !HasSidecars(liveDatabasePath, nonemptyOnly: true) &&
                await MatchesSnapshotAsync(liveDatabasePath, marker.StagedFilePath, cancellationToken)
                    .ConfigureAwait(false);

            // Persist uncertainty before revoking success so that a second startup cannot replay the swap.
            if (!canRollBack && !marker.UnverifiedLegacyRestore)
            {
                await WriteJsonAsync(
                    GetMarkerPath(dataDirectory),
                    marker with { UnverifiedLegacyRestore = true },
                    cancellationToken).ConfigureAwait(false);
            }

            if (recorded)
            {
                File.Delete(appliedPath);
            }

            if (!canRollBack)
            {
                throw new MagpieException(
                    "Cannot verify the previous SQLite restore. Automatic rollback could overwrite newer data. " +
                    "Startup stopped to preserve the database and restore files for manual recovery.");
            }

            return false;
        }

        if (failed is null || !Matches(failed.RequestId, failed.BackupId, failed.FailedAtUtc))
        {
            return false;
        }

        if (GetRecoveryValidationError(liveDatabasePath) is { } error)
        {
            throw new MagpieException(
                $"The previous SQLite restore failed and the live database is unusable. {error} " +
                "Startup stopped to preserve the database and restore files for manual recovery.");
        }

        if (!marker.RequestId.HasValue && string.IsNullOrWhiteSpace(marker.RollbackReason) &&
            File.Exists(rollbackPath) &&
            !await MatchesRollbackAsync(liveDatabasePath, rollbackPath, cancellationToken).ConfigureAwait(false))
        {
            throw new MagpieException(
                "The previous SQLite restore failed, but the live database differs from the original. " +
                "Startup stopped to preserve both copies for manual recovery.");
        }

        return true;
    }

    private async Task<TMarker?> ReadMarkerAsync<TMarker>(string markerPath, CancellationToken cancellationToken)
        where TMarker : class
    {
        try
        {
            var json = await File.ReadAllTextAsync(markerPath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<TMarker>(json, MarkerJsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Reading restore marker {MarkerPath} failed.", markerPath);
            return null;
        }
    }

    private void SaveLiveDatabaseForRollback(string liveDatabasePath, string rollbackPath)
    {
        if (File.Exists(rollbackPath))
        {
            EnsureUsableRollback(rollbackPath);
            return;
        }

        if (!File.Exists(liveDatabasePath))
        {
            logger.LogInformation(
                "No database at {LiveDatabasePath}; restore continues without rollback copy.",
                liveDatabasePath);
            return;
        }

        DeleteRollbackTempFiles(rollbackPath);

        var rollbackTempPath = rollbackPath + RollbackTempSuffix;
        File.Copy(liveDatabasePath, rollbackTempPath, overwrite: true);

        foreach (var (live, saved) in EnumerateSidecars(liveDatabasePath, rollbackPath))
        {
            if (File.Exists(live))
            {
                var savedTempPath = saved + RollbackTempSuffix;
                File.Copy(live, savedTempPath, overwrite: true);
                File.Move(savedTempPath, saved, overwrite: true);
            }
        }

        File.Move(rollbackTempPath, rollbackPath, overwrite: true);
    }

    private string? GetRestoreValidationError(string databasePath) =>
        HasSidecars(databasePath, nonemptyOnly: true)
            ? "The SQLite backup has unexpected sidecar files."
            : GetDatabaseValidationError(databasePath);

    private string? GetDatabaseValidationError(
        string databasePath,
        ValidationPurpose purpose = ValidationPurpose.Restore,
        bool recoverSidecars = false)
    {
        if (!File.Exists(databasePath))
        {
            return "The database file was missing.";
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = recoverSidecars
                ? databasePath
                : $"file:{Uri.EscapeDataString(Path.GetFullPath(databasePath))}?immutable=1",
            Mode = recoverSidecars ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        try
        {
            using var connection = new SqliteConnection(connectionString.ConnectionString);
            connection.Open();
            SqliteUnicodeLower.Register(connection);

            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT count(*)
                FROM sqlite_master AS m, pragma_table_xinfo(m.name) AS c
                WHERE m.type = 'table' AND (m.name, c.name) IN (
                    ('__EFMigrationsHistory', 'MigrationId'), ('auth_user', 'Username'),
                    ('extension_extension', 'AssemblyName'), ('content_hierarchyItem', 'ContentType')
                );
                """;
            if (command.ExecuteScalar() is not 4L)
            {
                return "The SQLite backup is missing required Magpie tables.";
            }

            command.CommandText = "SELECT MigrationId, ProductVersion FROM __EFMigrationsHistory;";
            var applied = new HashSet<string>(StringComparer.Ordinal);
            using (var reader = command.ExecuteReader())
            {
                if (!reader.HasRows)
                {
                    return "The SQLite backup has no Magpie migration history.";
                }

                if (purpose == ValidationPurpose.Inventory)
                {
                    return null;
                }

                while (reader.Read())
                {
                    if (reader.GetValue(0) is not string id || string.IsNullOrWhiteSpace(id) ||
                        reader.GetValue(1) is not string version || string.IsNullOrWhiteSpace(version) ||
                        !applied.Add(id))
                    {
                        return "The SQLite backup has invalid Magpie migration history.";
                    }
                }
            }

            var migrations = context.Database.GetMigrations().ToArray();
            if (migrations.Length == 0 || !applied.Contains(migrations[0]) ||
                applied.Except(migrations).Any(id => purpose != ValidationPurpose.Recovery ||
                    string.CompareOrdinal(id, migrations[^1]) >= 0))
            {
                return "The SQLite backup has unknown or incomplete Magpie migrations.";
            }

            if (!HasCompatibleSchema(connection, migrations, applied))
            {
                return "The SQLite backup does not have the required Magpie schema.";
            }

            command.CommandText = "PRAGMA quick_check(1);";
            return command.ExecuteScalar() is "ok" ? null : "The SQLite backup failed its integrity check.";
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(ex, "Could not validate SQLite backup {DatabasePath}.", databasePath);
            return "The SQLite backup is unreadable or corrupt.";
        }
    }

    private bool HasCompatibleSchema(SqliteConnection connection, string[] migrations, HashSet<string> applied)
    {
        using var reference = new SqliteConnection("Data Source=:memory:");
        reference.Open();
        SqliteUnicodeLower.Register(reference);
        ApplyMigrations(reference, recorded: true);
        var expected = ReadSchema(reference);

        if (!expected.Any(c => c.Table == "extension_activationState" && c.Column == "Generation") ||
            !expected.Any(c => c.Table == "extension_extension" && c.Column == "PackageId"))
        {
            return false;
        }

        var tables = expected.Select(column => column.Table).ToHashSet(StringComparer.Ordinal);
        if (!expected.SetEquals(ReadSchema(connection).Where(column => tables.Contains(column.Table))))
        {
            return false;
        }

        if (!migrations.All(applied.Contains))
        {
            using var trial = new SqliteConnection("Data Source=;Pooling=False");
            trial.Open();
            SqliteUnicodeLower.Register(trial);
            connection.BackupDatabase(trial);
            ApplyMigrations(trial, recorded: false);
        }

        return true;

        void ApplyMigrations(SqliteConnection target, bool recorded)
        {
            var migrator = context.GetService<IMigrator>();
            using var command = target.CreateCommand();
            for (var i = 0; i < migrations.Length; i++)
            {
                if (applied.Contains(migrations[i]) == recorded)
                {
                    command.CommandText = migrator.GenerateScript(i == 0 ? null : migrations[i - 1], migrations[i]);
                    command.ExecuteNonQuery();
                }
            }
        }
    }

    private async Task RecordRestoreAppliedAsync(
        string dataDirectory,
        RestorePendingMarker pending,
        CancellationToken cancellationToken)
    {
        var appliedAtUtc = timeProvider.GetUtcNow().UtcDateTime;
        var marker = new RestoreAppliedMarker
        {
            RequestId = pending.RequestId,
            BackupId = pending.BackupId,
            AppliedAtUtc = appliedAtUtc
        };
        await WriteJsonAsync(
            Path.Combine(dataDirectory, RestoreAppliedFileName),
            marker,
            cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "Recorded restore-applied marker for backup {BackupId} at {AppliedAtUtc}.",
            pending.BackupId,
            appliedAtUtc);
    }

    private async Task<string?> GetBackupDirectoryDeniedReasonAsync(string action, CancellationToken cancellationToken)
    {
        if (_canWriteBackupDirectory is null)
        {
            var backupDirectory = await GetBackupDirectoryAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(backupDirectory);
                await File.Create(Path.Combine(backupDirectory, Path.GetRandomFileName()), 1, FileOptions.DeleteOnClose)
                    .DisposeAsync()
                    .ConfigureAwait(false);
                _canWriteBackupDirectory = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Writing to the backup directory {BackupDirectory} failed.", backupDirectory);
                _canWriteBackupDirectory = false;
            }
        }

        return _canWriteBackupDirectory.Value ? null : $"{action} needs write access to the backup directory";
    }

    private async Task<string> GetBackupDirectoryAsync(CancellationToken cancellationToken)
    {
        var settingsGroup = await settingsRepository.GetByIdAsync(
            new SettingsGroupLookupKey(null, SettingsGroupName),
            cancellationToken).ConfigureAwait(false);

        var backupFolder = settingsGroup?.Settings
            .FirstOrDefault(s => s.Key == BackupDirectorySettingKey)?.Value
            ?? DefaultBackupDirectory;

        if (!Path.IsPathRooted(backupFolder))
        {
            backupFolder = Path.Combine(hostEnvironment.DataRoot, backupFolder);
        }

        return backupFolder;
    }

    private BackupInfo? CreateBackupInfo(string path)
    {
        var parsed = ParseBackupFileName(Path.GetFileNameWithoutExtension(path));
        var info = new FileInfo(path);
        var metadata = ReadBackupMetadata(path, parsed.Id);
        if (metadata is null)
        {
            if (GetDatabaseValidationError(path, ValidationPurpose.Inventory) is not null)
            {
                return null;
            }

            metadata = CreateFallbackBackupMetadata(parsed.Id, info.CreationTimeUtc);
        }

        return new BackupInfo
        {
            Id = parsed.Id,
            Name = parsed.Name,
            CreatedAt = metadata.CreatedAtUtc,
            SizeBytes = info.Length,
            Kind = metadata.Kind
        };
    }

    private BackupMetadata? ReadBackupMetadata(string backupPath, string backupId)
    {
        var metadataPath = GetBackupMetadataPath(backupPath);
        if (!File.Exists(metadataPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(metadataPath);
            var metadata = JsonSerializer.Deserialize<BackupMetadata>(json, MarkerJsonOptions);
            if (metadata is null ||
                !string.Equals(metadata.BackupId, backupId, StringComparison.Ordinal) ||
                metadata.CreatedAtUtc == default)
            {
                logger.LogWarning(
                    "Backup metadata {MetadataPath} is invalid; marking backup {BackupId} as manual.",
                    metadataPath,
                    backupId);
                return null;
            }

            return metadata with
            {
                Kind = NormalizeBackupKind(metadata.Kind)
            };
        }
        catch (JsonException ex)
        {
            logger.LogWarning(
                ex,
                "Reading backup metadata {MetadataPath} failed; marking backup {BackupId} as manual.",
                metadataPath,
                backupId);
            return null;
        }
    }

    private sealed record RestoreAppliedMarker
    {
        public Guid? RequestId { get; init; }

        public string? BackupId { get; init; }

        public required DateTime AppliedAtUtc { get; init; }
    }

    private sealed record RestoreFailedMarker
    {
        public Guid? RequestId { get; init; }

        public string? BackupId { get; init; }

        public required string Reason { get; init; }

        public required DateTime FailedAtUtc { get; init; }
    }

    private sealed record RestorePendingMarker
    {
        public Guid? RequestId { get; init; }

        public required string StagedFilePath { get; init; }

        public string? SnapshotHash { get; init; }

        public required string BackupId { get; init; }

        public required DateTime RequestedAtUtc { get; init; }

        public int Attempt { get; init; }

        public bool SwapCommitted { get; init; }

        public string? RollbackReason { get; init; }

        public bool UnverifiedLegacyRestore { get; init; }
    }

    private sealed record BackupMetadata
    {
        public required string BackupId { get; init; }

        public BackupKind Kind { get; init; } = BackupKind.Manual;

        public required DateTime CreatedAtUtc { get; init; }
    }

    private sealed record OptimizationMarker
    {
        public required DateTime OptimizedAtUtc { get; init; }
    }
}
