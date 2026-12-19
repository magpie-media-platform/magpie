using System;
using System.Collections.Generic;
using System.Linq;

namespace Magpie.Extensions.MediaServers;

internal sealed class MediaServerItemMatch
{
    private int _bestCount;
    private string? _bestType;

    public string? ItemId { get; private set; }

    public void Consider(
        string itemId,
        string? itemType,
        IEnumerable<KeyValuePair<string, string>> expected,
        Func<string, IEnumerable<string?>> readIds,
        Func<string, string, bool> matches)
    {
        if (string.Equals(itemType, "season", StringComparison.OrdinalIgnoreCase) &&
            expected.Any(pair => string.Equals(pair.Key, "imdb", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var matchingSources = 0;
        foreach (var (source, value) in expected)
        {
            var ids = readIds(source).Where(id => !string.IsNullOrWhiteSpace(id)).ToArray();
            if (ids.Length == 0)
            {
                continue;
            }

            if (!ids.Any(id => matches(value, id!)))
            {
                return;
            }

            matchingSources++;
        }

        if (matchingSources > _bestCount)
        {
            _bestCount = matchingSources;
            _bestType = itemType;
            ItemId = itemId;
        }
        else if (matchingSources == _bestCount && itemType != _bestType)
        {
            ItemId = null;
        }
    }
}
