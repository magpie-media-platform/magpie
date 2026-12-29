using System;
using System.Collections.Generic;
using System.Linq;

namespace Magpie.Extensions.Torznab;

internal sealed record TorznabCapabilities
{
    public string? ServerTitle { get; init; }

    public int? MaximumResults { get; init; }

    public required IReadOnlyDictionary<string, string[]> SearchParameters { get; init; }

    public string[]? GetParameters(string searchType)
    {
        return SearchParameters.GetValueOrDefault(searchType switch
        {
            "tvsearch" => "tv-search",
            "search" => "search",
            _ => $"{searchType}-search"
        });
    }

    public bool SupportsKeyword(string searchType)
    {
        return GetParameters(searchType) is { } parameters &&
        (parameters.Length == 0 || parameters.Contains("q", StringComparer.OrdinalIgnoreCase));
    }
}
