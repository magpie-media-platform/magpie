using System.Collections.Generic;

using Magpie.Models;

namespace Magpie.Extensions.Plex;

internal sealed record PlexLibrariesResult
{
    public IReadOnlyList<SettingSchemaOption> Options { get; init; } = [];

    public ConfigurationFailureKind FailureKind { get; init; }
}
