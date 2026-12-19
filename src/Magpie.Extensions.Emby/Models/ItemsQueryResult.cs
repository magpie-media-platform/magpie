using System.Collections.Generic;

namespace Magpie.Extensions.Emby.Models;

internal sealed record ItemsQueryResult<T>
{
    public List<T>? Items { get; init; }
}
