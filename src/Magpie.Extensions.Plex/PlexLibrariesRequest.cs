using System;
using System.Collections.Generic;

namespace Magpie.Extensions.Plex;

internal sealed record PlexLibrariesRequest
{
    public Guid? MediaServerId { get; init; }

    public IReadOnlyDictionary<string, string>? Settings { get; init; }
}
