using System.Collections.Generic;

namespace Magpie.Extensions.Emby.Models;

internal sealed record ItemSummary
{
    public string? Id { get; set; }

    public string? Name { get; set; }

    public string? Type { get; set; }

    public Dictionary<string, string>? ProviderIds { get; set; }
}
