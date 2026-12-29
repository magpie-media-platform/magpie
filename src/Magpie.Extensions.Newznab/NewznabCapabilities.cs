using System;
using System.Collections.Generic;
using System.Linq;

namespace Magpie.Extensions.Newznab;

internal sealed record NewznabCapabilities
{
    public string? ServerTitle { get; set; }

    public int? MaximumResults { get; set; }

    public IReadOnlyDictionary<string, string[]> SearchParameters { get; set; } = new Dictionary<string, string[]>();

    public string[]? GetParameters(string searchType)
    {
        var mode = searchType switch
        {
            "tvsearch" => "tv-search",
            "search" => "search",
            _ => $"{searchType}-search",
        };

        return SearchParameters.GetValueOrDefault(mode);
    }

    public bool SupportsKeyword(string searchType)
    {
        return GetParameters(searchType) is { } parameters &&
        (parameters.Length == 0 || parameters.Contains("q", StringComparer.OrdinalIgnoreCase));
    }
}
