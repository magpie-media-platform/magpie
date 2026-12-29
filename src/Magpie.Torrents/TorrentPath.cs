using System.Collections.Generic;
using System.Linq;

namespace Magpie.Torrents;

internal static class TorrentPath
{
    internal static string? Resolve(string? directory, IEnumerable<string?> files)
    {
        string[] roots = [.. files.Select(path => path?.Split('/')[0] ?? string.Empty).Distinct()];
        var root = roots.Length == 1 ? roots[0] : null;
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(root) ||
            root is "." or ".." || root.IndexOfAny(['/', '\\']) >= 0)
        {
            return null;
        }

        var separator = directory.Contains('\\') ? '\\' : '/';
        return $"{directory.TrimEnd('/', '\\')}{separator}{root}";
    }
}
