using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

using Magpie.Models.Enums;
using Magpie.Sdk.Services;

namespace Magpie.Core.Jobs;

internal sealed class ImportFileRecovery(IFileSystem fileSystem)
{
    internal long? GetSizeIfPresent(string path)
    {
        try
        {
            return fileSystem.GetFileSize(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal async Task<string?> RestoreTransferAsync(ImportRecoveryFile file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sourceSize = GetSizeIfPresent(file.Source);
        var destinationSize = GetSizeIfPresent(file.Destination);
        var stagedSize = file.PrivatePath is null ? null : GetSizeIfPresent(file.PrivatePath);
        var sourceSafe = sourceSize == file.Size && Matches(file.Source, file.SourceIdentity, file.SourceVersion);

        if (destinationSize is null && stagedSize is null)
        {
            if (sourceSafe)
            {
                return null;
            }

            return sourceSize is null
                ? "The import source and transferred files are missing."
                : "File recovery could not confirm ownership of the import source.";
        }

        if (destinationSize is not null && stagedSize is not null)
        {
            return "Both the staged file and the destination exist. File recovery cannot select a safe copy.";
        }

        var path = stagedSize is not null ? file.PrivatePath! : file.Destination;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(Path.GetFullPath(file.Source), Path.GetFullPath(path), comparison))
        {
            return "File recovery cannot remove the import source.";
        }

        var identity = fileSystem.GetFileIdentity(path);
        if (sourceSafe && identity == file.SourceIdentity)
        {
            return "File recovery cannot remove a file that shares the import source identity.";
        }

        if (stagedSize is not null)
        {
            if (file.Identity is null || identity != file.Identity ||
                file.PublishedVersion is not null && fileSystem.GetFileVersion(path) != file.PublishedVersion)
            {
                return "File recovery could not confirm ownership of the staged file.";
            }
        }
        else
        {
            if (identity is null)
            {
                return "File recovery could not read the destination file identity.";
            }

            if (identity != file.Identity || destinationSize != file.Size ||
                !await VerifyDestinationAsync(file, sourceSafe, cancellationToken).ConfigureAwait(false))
            {
                return "The destination file no longer matches its recorded identity or version.";
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (sourceSafe)
        {
            fileSystem.DeleteFile(path);
            return null;
        }

        if (file.Mode == ImportMode.Move && sourceSize is null && (stagedSize ?? destinationSize) == file.Size &&
            file.SourceVersion is not null && fileSystem.GetFileVersion(path) == file.SourceVersion &&
            fileSystem.GetStorageCapacity(path)?.VolumeId is { Length: > 0 } volume &&
            volume == fileSystem.GetStorageCapacity(file.Source)?.VolumeId)
        {
            fileSystem.Move(path, file.Source);
            return null;
        }

        return "File recovery could not restore the original import source.";
    }

    private async Task<bool> VerifyDestinationAsync(
        ImportRecoveryFile file,
        bool sourceSafe,
        CancellationToken cancellationToken)
    {
        var version = fileSystem.GetFileVersion(file.Destination);
        if (version is null)
        {
            return false;
        }

        if (version == file.PublishedVersion)
        {
            return true;
        }

        if (!sourceSafe)
        {
            return false;
        }

        using var source = fileSystem.OpenRead(file.Source);
        using var destination = fileSystem.OpenRead(file.Destination);
        var sourceHash = await SHA256.HashDataAsync(source, cancellationToken).ConfigureAwait(false);
        var targetHash = await SHA256.HashDataAsync(destination, cancellationToken).ConfigureAwait(false);

        return sourceHash.AsSpan().SequenceEqual(targetHash) &&
            Matches(file.Source, file.SourceIdentity, file.SourceVersion) &&
            Matches(file.Destination, file.Identity, version);
    }

    internal bool TryRestoreBackup(ImportReplacementBackup backup)
    {
        var backupSize = GetSizeIfPresent(backup.BackupPath);
        var originalSize = GetSizeIfPresent(backup.OriginalPath);
        if (backupSize is null)
        {
            return originalSize == backup.OriginalSize &&
                Matches(backup.OriginalPath, backup.Identity, backup.Version);
        }

        if (originalSize is not null || backupSize != backup.OriginalSize ||
            !Matches(backup.BackupPath, backup.Identity, backup.Version))
        {
            return false;
        }

        fileSystem.Move(backup.BackupPath, backup.OriginalPath);
        return true;
    }

    private bool Matches(string path, string? identity, string? version) =>
        identity is not null && version is not null &&
        fileSystem.GetFileIdentity(path) == identity && fileSystem.GetFileVersion(path) == version;
}
