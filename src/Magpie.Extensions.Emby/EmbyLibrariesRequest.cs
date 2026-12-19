using System;
using System.Collections.Generic;

namespace Magpie.Extensions.Emby;

internal sealed record EmbyLibrariesRequest
{
    public Guid? MediaServerId { get; init; }

    public IReadOnlyDictionary<string, string>? Settings { get; init; }
}
