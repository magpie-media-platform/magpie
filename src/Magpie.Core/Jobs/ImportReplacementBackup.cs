namespace Magpie.Core.Jobs;

internal readonly record struct ImportReplacementBackup(
    string OriginalPath,
    string BackupPath,
    long OriginalSize,
    string? Identity = null,
    string? Version = null);
