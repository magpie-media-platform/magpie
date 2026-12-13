using Magpie.Models.Enums;

namespace Magpie.Core.Jobs;

internal readonly record struct ImportRecoveryFile(
    string Source,
    string Destination,
    ImportMode Mode,
    long Size,
    string? SourceIdentity = null,
    string? PrivatePath = null,
    string? Identity = null,
    string? SourceVersion = null,
    string? PublishedVersion = null);
